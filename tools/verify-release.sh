#!/usr/bin/env bash
set -euo pipefail
tag=$1
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Daybook/Daybook.csproj | tr -d '\r')
if [[ ! "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ || "$tag" != "v$version" ]]; then
    echo "Release tag and project version disagree" >&2
    exit 1
fi
printf 'VERSION=%s\n' "$version"
