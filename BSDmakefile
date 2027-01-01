# SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
# SPDX-License-Identifier: MIT
#
# BSD make (FreeBSD, OpenBSD, NetBSD bmake) reads BSDmakefile before Makefile.
# Tazel's Makefile uses GNU Make features; direct BSD make users to gmake.

.MAIN: require-gmake

require-gmake:
	@echo "Error: Tazel's Makefile requires GNU Make." >&2
	@echo "Please run 'gmake' instead of 'make' (install GNU Make if needed)." >&2
	@false

.DEFAULT:
	@echo "Error: Tazel's Makefile requires GNU Make." >&2
	@echo "Please run 'gmake $(.TARGET)' instead of 'make $(.TARGET)'." >&2
	@false
