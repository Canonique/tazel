<!-- SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND 0BSD -->

# Messages for Programs

[Français](messages_fr-FR.md)

A program that starts Tazel, such as an IDE or a CI system, reads its messages with `--message-format=jsonl` or
`--message-format=xml`. The formats for people are in [Commands](commands.md#message-formats).

```sh
tazel build //... --message-format=jsonl
```

```json
{"kind":"start","protocol":1,"tazel":"0.9.0"}
{"kind":"status","text":"loading the module for linux-amd64, debug"}
{"kind":"action","done":1,"total":2,"description":"Compiling a.c"}
{"kind":"success","message":"built 1 target"}
```

- **`jsonl`:** one JSON object on each line, its `kind` first.
- **`xml`:** one `<tazel>` document with an element for each message and one in it for each field. The items of a list are
  `<item>`, the rows of a table `<row>` with `<cell>`. A control character that XML cannot hold becomes U+FFFD. Instead
  of a `start` message, `<tazel>` has the attributes `protocol` and `version`.

## What May Change

- **New kinds and fields can come with every version of Tazel.** Skip what you do not know.
- **`protocol` goes up** when a kind or a field goes away or means something else. Stop, or warn, when it is higher than the one
  you know.
- **The texts are for people** and change at any time, and so does the order of messages that come from different actions. Decide
  by `kind`, `code` and `status`, and by the exit status of Tazel.
- A field without a value is left out.

## Commands That Print JSON

`tazel version -o json` and the JSON formats of `tazel query` print a document. With `--message-format=jsonl` it is the `text`
of an `output` message, which then has `"format":"json"`. To get the document alone, leave `--message-format` out.

## Problems with Their Place

With `jsonl` and `xml`, each problem that a compiler, assembler or linker prints is a `diagnostic` message too, after the `action` or
`action-failed` message whose `output` has the whole text. Tazel knows the forms of GCC, Clang, Zig, MSVC, GNU as, GNU ld, LLD
and mold; what it does not know is in `output` alone. A linker often names no line, and sometimes no file. An action that is up
to date does not run, so its warnings do not come again.

An error in project files that names places is a `diagnostic` for each of them, and then one `error` with the whole text.

## Kinds and Fields

| Kind | Field | Value |
| --- | --- | --- |
| `start` | `protocol` | the version of the messages, `1` |
| `start` | `tazel` | the version of Tazel |
| `status` | `text` | what Tazel does now |
| `action` | `done` | how many actions have ended |
| `action` | `total` | how many there are |
| `action` | `description` | what the action makes, such as `Compiling a.c` |
| `action` | `target` | the label of the target it belongs to |
| `action` | `output` | what its command printed |
| `action-failed` | `description` | as above |
| `action-failed` | `target` | as above |
| `action-failed` | `command` | the command line, a list |
| `action-failed` | `output` | what it printed |
| `error` | `code` | the code that `tazel explain` takes |
| `error` | `message` | what is wrong |
| `error` | `help` | what to do |
| `error` | `joke` | a light line, for people |
| `diagnostic` | `severity` | `error`, `warning` or `note` |
| `diagnostic` | `code` | the code of Tazel's error, or the tool's own, such as `CS1002`, `C2065` or `-Wunused-variable` |
| `diagnostic` | `message` | what is wrong |
| `diagnostic` | `file` | the file, relative to the module, or its full path outside it |
| `diagnostic` | `line` | the line, from 1 |
| `diagnostic` | `column` | the column, from 1, as the tool counts it |
| `diagnostic` | `target` | the label of the target that was being built, for a problem of a compiler or linker |
| `diagnostic` | `width` | how many characters it is about |
| `diagnostic` | `label` | what to say at that place |
| `diagnostic` | `source` | the text of the line |
| `diagnostic` | `help` | what to do |
| `diagnostic` | `joke` | a light line, for people |
| `warning` | `message` | what to look at |
| `success` | `message` | what has worked |
| `test-plan` | `total` | how many tests will run or be looked up; with several platforms one message for each, to be added up |
| `test-started` | `label` | the label of a test that begins to run; a cached one does not |
| `test` | `label` | the label of the test |
| `test` | `status` | `passed`, `cached`, `failed`, `timed-out`, `flaky`, `flaky-failed`, `not-built`, `built-not-tested` or `not-run` |
| `test` | `seconds` | how long it ran |
| `test` | `reports` | the JUnit XML files with the cases of the test, a list, when its framework writes them |
| `test-output` | `label` | the label of the test |
| `test-output` | `text` | a line it printed, with `--test-output=streamed` |
| `test-log` | `label` | the label of the test |
| `test-log` | `log` | all that it printed |
| `test-summary` | `passed` | how many tests passed |
| `test-summary` | `failed` | how many failed |
| `test-summary` | `not-tested` | how many were built for another platform; left out at 0 |
| `test-summary` | `not-run` | how many did not run; left out at 0 |
| `test-summary` | `total` | how many there are |
| `program` | `label` | the label of the program, with `tazel run --print-command` |
| `program` | `program` | its file |
| `program` | `arguments` | its arguments, a list |
| `program` | `environment` | the variables it gets besides those of Tazel, a list of `NAME=value` |
| `program` | `directory` | the directory it starts in |
| `output` | `text` | what the command prints as its result |
| `output` | `format` | `json` when the text is a JSON document |
| `table` | `columns` | the header, a list |
| `table` | `rows` | the rows, each a list |
| `explanation` | `code` | the code of the error |
| `explanation` | `title` | its name |
| `explanation` | `where` | the files it is about |
| `explanation` | `text` | what it means |
| `explanation` | `wrong` | an example that causes it |
| `explanation` | `right` | the same without it |
| `explanation` | `related` | codes that are close to it, a list |
