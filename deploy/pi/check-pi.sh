#!/bin/sh
set -eu
script_dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
cd "$script_dir"
if [ "$(uname -m)" != "aarch64" ]; then
    echo 'This package requires 64-bit ARM Linux (aarch64).' >&2
    exit 1
fi
chmod +x ./SER-AI
exec ./SER-AI --config "$script_dir/ser-ai.example.json" self-test
