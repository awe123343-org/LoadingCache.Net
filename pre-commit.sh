#!/usr/bin/env bash

set -euo pipefail

ROOT_DIR=$(git rev-parse --show-toplevel)
cd "$ROOT_DIR" || exit 1

git --no-pager diff --color=always

make install-tools

COMMAND_FAILURES=0
make format-pre-commit || COMMAND_FAILURES=$((COMMAND_FAILURES + 1))

# Include both staged and unstaged tracked changes.
if [ "$COMMAND_FAILURES" -gt 0 ] || ! git diff --quiet HEAD --; then
    make check-format-changes
    exit 1
fi

make format-success
