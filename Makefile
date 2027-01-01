# SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
# SPDX-License-Identifier: MIT
#
# Top-level GNU Make helper for Tazel: builds the C11 native client incrementally
# with strict compiler warnings and orchestrates MSBuild/.NET tasks on top of
# Tazel.slnx. Compatible with GNU Make 3.81+ (Linux and macOS).

.DEFAULT_GOAL := help

# --- Configuration (overridable on the command line) ---
DOTNET        ?= dotnet
PYTHON        ?= python3
SOLUTION      ?= Tazel.slnx
CONFIG        ?= Debug
RID           ?=
TEST_ARGS     ?=
PUBLISH_ARGS  ?=
TAZEL_CLIENT  ?= true

CC            ?= cc
CFLAGS_OPT    ?= -O2
CFLAGS_EXTRA  ?=
LDFLAGS_EXTRA ?=

CLIENT_DIR    := src/Canonique.Tazel.Client
CLIENT_OUT    ?= artifacts/client
PUBLISH_OUT   ?= artifacts/publish
PACKAGES_OUT  ?= artifacts/packages
COVERAGE_OUT  ?= artifacts/coverage

# Windows has a file of its own, which MSVC compiles; it is formatted here as well.
CLIENT_WINDOWS := $(CLIENT_DIR)/Tazel.Platform.Windows.c
CLIENT_SRCS   := $(filter-out $(CLIENT_WINDOWS),$(wildcard $(CLIENT_DIR)/*.c))
CLIENT_HDRS   := $(wildcard $(CLIENT_DIR)/*.h)
CLIENT_OBJS   := $(patsubst $(CLIENT_DIR)/%.c,$(CLIENT_OUT)/%.o,$(CLIENT_SRCS))
CLIENT_DEPS   := $(CLIENT_OBJS:.o=.d)
CLIENT_BIN    := $(CLIENT_OUT)/tazel

# --- Strict C11 warning flags (portable across GCC, Clang, Apple Clang; never -Weverything) ---
C_COMMON_WARNINGS := \
	-std=c11 -pedantic-errors -Wall -Wextra -Werror \
	-Wshadow -Wconversion -Wsign-conversion -Wdouble-promotion \
	-Wformat=2 -Wformat-security -Wformat-nonliteral \
	-Wstrict-prototypes -Wold-style-definition -Wmissing-prototypes -Wmissing-declarations \
	-Wredundant-decls -Wnested-externs -Wcast-qual -Wcast-align -Wwrite-strings \
	-Wpointer-arith -Wundef -Wbad-function-cast -Wstrict-overflow=5 \
	-Wswitch-default -Wswitch-enum -Wunreachable-code -Wnull-dereference \
	-Wvla -Wfloat-equal -Wfloat-conversion -Winit-self -Wmissing-include-dirs \
	-Warray-bounds -Wimplicit-fallthrough -Wuninitialized -Wdate-time \
	-Wdisabled-optimization -Wpacked -Wunused -Wunused-macros \
	-Wcast-function-type -Wdeprecated-declarations -Wenum-conversion -Wint-conversion \
	-Wincompatible-pointer-types -Wimplicit-function-declaration -Wimplicit-int \
	-Woverlength-strings -Wpointer-sign -Wunused-const-variable

C_GCC_WARNINGS := \
	-Wduplicated-cond -Wduplicated-branches -Wlogical-op -Walloc-zero \
	-Wtrampolines -Wjump-misses-init -Wformat-overflow=2 -Wformat-truncation=2 \
	-Wformat-signedness -Wstringop-overflow=4 -Wstringop-truncation -Wrestrict \
	-Warith-conversion -Wshift-overflow=2 -Wmaybe-uninitialized -Wstrict-aliasing=3 \
	-Wcast-align=strict -Wbidi-chars=any -Wnormalized=nfc -Wuse-after-free=3 \
	-Wdangling-pointer=2 -Wfree-nonheap-object -Wunsuffixed-float-constants

C_CLANG_WARNINGS := \
	-Wassign-enum -Wcomma -Wconditional-uninitialized -Widiomatic-parentheses \
	-Wimplicit-int-conversion -Wshorten-64-to-32 -Wmissing-variable-declarations \
	-Wunreachable-code-aggressive -Wunreachable-code-break -Wunreachable-code-loop-increment \
	-Wunreachable-code-return -Wloop-analysis -Wfor-loop-analysis -Wshift-sign-overflow \
	-Wtautological-compare -Wtautological-type-limit-compare -Wtautological-unsigned-zero-compare \
	-Wshadow-all -Wdocumentation -Wdocumentation-pedantic -Wthread-safety \
	-Wused-but-marked-unused -Warray-bounds-pointer-arithmetic -Wbool-conversion \
	-Wconstant-conversion -Wliteral-conversion -Wnull-conversion -Wstring-conversion \
	-Wformat-pedantic -Wformat-type-confusion -Wover-aligned -Wempty-translation-unit \
	-Wfloat-overflow-conversion -Wfloat-zero-conversion -Winfinite-recursion \
	-Wnewline-eof -Wsometimes-uninitialized -Wstatic-in-inline -Wstring-plus-int \
	-Wunneeded-internal-declaration

CC_VERSION_STR := $(shell $(CC) --version 2>&1)
ifneq (,$(findstring clang,$(CC_VERSION_STR)))
	C_FLAVOR_WARNINGS := $(C_CLANG_WARNINGS)
else ifneq (,$(findstring Clang,$(CC_VERSION_STR)))
	C_FLAVOR_WARNINGS := $(C_CLANG_WARNINGS)
else ifneq (,$(findstring GCC,$(CC_VERSION_STR)))
	C_FLAVOR_WARNINGS := $(C_GCC_WARNINGS)
else ifneq (,$(findstring Free Software Foundation,$(CC_VERSION_STR)))
	C_FLAVOR_WARNINGS := $(C_GCC_WARNINGS)
else
	C_FLAVOR_WARNINGS :=
endif

CLIENT_CFLAGS := $(C_COMMON_WARNINGS) $(C_FLAVOR_WARNINGS) $(CFLAGS_OPT) $(CFLAGS_EXTRA)

ifneq ($(strip $(RID)),)
	PUBLISH_RID_FLAG := -r $(RID)
else
	PUBLISH_RID_FLAG :=
endif

# --- Phony targets ---
.PHONY: help all build rebuild test coverage publish pack docs check-translations \
        client client-check client-format clean clean-client

help:
	@echo "Tazel GNU Make helper (internal developer and release orchestration)"
	@echo ""
	@echo "Targets:"
	@echo "  all                 Build the .NET solution and the C11 native client"
	@echo "  build               Build $(SOLUTION) via MSBuild (CONFIG=$(CONFIG))"
	@echo "  rebuild             Non-incremental rebuild of $(SOLUTION) (CONFIG=$(CONFIG))"
	@echo "  test                Run tests via dotnet test (use TEST_ARGS=... to filter)"
	@echo "  coverage            Run tests with Coverlet Cobertura output in $(COVERAGE_OUT)"
	@echo "  publish             Publish Canonique.Tazel (set RID=..., CC=..., TAZEL_CLIENT=true|false)"
	@echo "  pack                Pack NuGet packages into $(PACKAGES_OUT)"
	@echo "  client              Compile the C11 native client into $(CLIENT_BIN)"
	@echo "  client-check        Verify C11 client with gcc, clang, clang-tidy, and clang-format"
	@echo "  client-format       Format C11 client sources in-place with clang-format"
	@echo "  docs                Build DocFX reference documentation"
	@echo "  check-translations  Verify fr-FR documentation translation stamps"
	@echo "  clean               Clean MSBuild outputs and $(CLIENT_OUT)"
	@echo "  clean-client        Remove only $(CLIENT_OUT)"
	@echo ""
	@echo "Variables: CONFIG=$(CONFIG) RID='$(RID)' CC='$(CC)' DOTNET='$(DOTNET)' TEST_ARGS='$(TEST_ARGS)'"

all: build client

# --- C11 native client ---
client: $(CLIENT_BIN)

$(CLIENT_OUT):
	mkdir -p $(CLIENT_OUT)

$(CLIENT_OUT)/%.o: $(CLIENT_DIR)/%.c | $(CLIENT_OUT)
	$(CC) $(CLIENT_CFLAGS) -MMD -MP -c $< -o $@

$(CLIENT_BIN): $(CLIENT_OBJS)
	$(CC) $(CLIENT_OBJS) $(LDFLAGS_EXTRA) -o $@

-include $(CLIENT_DEPS)

client-check:
	@set -e; \
	tmpdir=$$(mktemp -d); \
	trap 'rm -rf "$$tmpdir"' EXIT; \
	if command -v gcc >/dev/null 2>&1; then \
		echo "==> Checking C11 client with gcc"; \
		gcc $(C_COMMON_WARNINGS) $(C_GCC_WARNINGS) -O2 $(CLIENT_SRCS) -o "$$tmpdir/tazel-gcc"; \
	fi; \
	if command -v clang >/dev/null 2>&1; then \
		echo "==> Checking C11 client with clang"; \
		clang $(C_COMMON_WARNINGS) $(C_CLANG_WARNINGS) -O2 $(CLIENT_SRCS) -o "$$tmpdir/tazel-clang"; \
	fi; \
	if command -v clang-tidy >/dev/null 2>&1; then \
		echo "==> Checking C11 client with clang-tidy"; \
		clang-tidy $(CLIENT_SRCS) -- -std=c11 -pedantic-errors -Wall -Wextra -O2; \
	fi; \
	if command -v clang-format >/dev/null 2>&1; then \
		echo "==> Checking C11 client formatting with clang-format"; \
		clang-format --dry-run --Werror $(CLIENT_SRCS) $(CLIENT_WINDOWS) $(CLIENT_HDRS); \
	fi

client-format:
	clang-format -i $(CLIENT_SRCS) $(CLIENT_WINDOWS) $(CLIENT_HDRS)

clean-client:
	rm -rf $(CLIENT_OUT)

# --- MSBuild / .NET orchestration ---
build:
	$(DOTNET) build $(SOLUTION) -c $(CONFIG)

rebuild:
	$(DOTNET) build $(SOLUTION) -c $(CONFIG) --no-incremental

test:
	$(DOTNET) test --solution $(SOLUTION) -c $(CONFIG) $(TEST_ARGS)

coverage:
	rm -rf $(COVERAGE_OUT)
	$(DOTNET) test --solution $(SOLUTION) -c $(CONFIG) --coverlet --coverlet-output-format cobertura --results-directory $(COVERAGE_OUT) $(TEST_ARGS)

publish:
	$(DOTNET) publish src/Canonique.Tazel -c $(CONFIG) $(PUBLISH_RID_FLAG) \
		-p:TazelClient=$(TAZEL_CLIENT) \
		-p:TazelClientCompiler="$(CC)" \
		-o $(PUBLISH_OUT) $(PUBLISH_ARGS)

pack:
	$(DOTNET) pack $(SOLUTION) -c Release -o $(PACKAGES_OUT)

docs:
	$(DOTNET) tool restore
	$(DOTNET) docfx docs/reference/docfx.json

check-translations:
	$(PYTHON) helpers/check-translations.py --language fr-FR

clean: clean-client
	$(DOTNET) clean $(SOLUTION) -c $(CONFIG)
