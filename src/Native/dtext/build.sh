#!/bin/sh
# Builds libdtext.so (e621ng's DText parser plus the C shim) into out/. Run by the SpankBank.Core build (see the csproj);
# does nothing (and succeeds) when g++ is missing, the web then shows descriptions as plain text.
cd "$(dirname "$0")" || exit 0
if ! command -v g++ >/dev/null 2>&1; then echo "dtext: g++ not found, skipping the native DText library"; exit 0; fi
mkdir -p out
g++ -O2 -shared -fPIC -std=c++20 -o out/libdtext.so dtext.cpp shim.cpp || { echo "dtext: build failed"; exit 0; }
