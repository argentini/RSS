#!/bin/sh
set -eu
cd "$(dirname "$0")"

for project in src/Generator src/Generator.Tests
do
    rm -rf "$project/bin" "$project/obj"
done

dotnet restore Generator.slnx
