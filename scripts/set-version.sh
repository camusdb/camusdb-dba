#!/usr/bin/env bash
#
# Set the version of the packages and pack them.
#
# The version is in one place, <Version> in Directory.Build.props, and every package has it. A package is
# a .csproj with <IsPackable>true</IsPackable> and a <PackageId>. Directory.Build.props sets IsPackable to
# false for the other projects (the command-line program, the tests and the examples).
#
# Usage:
#   scripts/set-version.sh 0.21.0                  # write the version, then pack
#   scripts/set-version.sh 0.21.0 --no-pack        # only write the version
#   scripts/set-version.sh 0.21.0 --dry-run        # show what changes, touch nothing
#   scripts/set-version.sh 0.21.0 -o /tmp/nupkg    # pack into another directory
#   scripts/set-version.sh 0.21.0 -c Debug         # pack another configuration
#
# The packages go to <repo>/nupkg by default. The script does not push them to nuget.org.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
PROPS="$REPO_ROOT/Directory.Build.props"

VERSION=""
CONFIGURATION="Release"
OUTPUT="$REPO_ROOT/nupkg"
PACK=1
DRY_RUN=0

usage() {
  sed -n '2,16p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
  exit "${1:-0}"
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    -h|--help)          usage 0 ;;
    --no-pack)          PACK=0; shift ;;
    --dry-run)          DRY_RUN=1; shift ;;
    -c|--configuration) CONFIGURATION="$2"; shift 2 ;;
    -o|--output)        OUTPUT="$2"; shift 2 ;;
    -*)                 echo "error: unknown option: $1" >&2; usage 1 ;;
    *)
      if [[ -n "$VERSION" ]]; then
        echo "error: unexpected argument: $1" >&2
        usage 1
      fi
      VERSION="$1"; shift ;;
  esac
done

if [[ -z "$VERSION" ]]; then
  echo "error: no version given" >&2
  usage 1
fi

# A NuGet version: 1.2.3, 1.2.3.4, 1.2.3-beta.1 or 1.2.3+build.5. A typo stops here, before it is written.
if [[ ! "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+(\.[0-9]+)?(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$ ]]; then
  echo "error: '$VERSION' is not a valid NuGet version (for example 0.21.0 or 0.21.0-rc.1)" >&2
  exit 1
fi

read_tag() { grep -oE "<$1>[^<]+</$1>" "$2" | head -n1 | sed -E "s#</?$1>##g"; }

current="$(read_tag Version "$PROPS")"

if [[ -z "$current" ]]; then
  echo "error: Directory.Build.props has no <Version>" >&2
  exit 1
fi

# Find the packages, so that a new one cannot be forgotten.
PACKABLE=()
SKIPPED=()
while IFS= read -r project; do
  if ! grep -qE '<IsPackable>[[:space:]]*true[[:space:]]*</IsPackable>' "$project"; then
    SKIPPED+=("$project")
    continue
  fi
  if ! grep -qE '<PackageId>' "$project"; then
    echo "error: ${project#"$REPO_ROOT"/} is packable but has no <PackageId>" >&2
    exit 1
  fi
  # A <Version> in the project file wins over Directory.Build.props, and then this script writes nothing.
  if grep -qE '<Version>' "$project"; then
    echo "error: ${project#"$REPO_ROOT"/} has its own <Version>. Remove it, so that Directory.Build.props sets it." >&2
    exit 1
  fi
  PACKABLE+=("$project")
done < <(find "$REPO_ROOT" -name '*.csproj' -not -path '*/bin/*' -not -path '*/obj/*' | sort)

if [[ ${#PACKABLE[@]} -eq 0 ]]; then
  echo "error: no packable projects found under $REPO_ROOT" >&2
  exit 1
fi

echo "Version:       ${current} -> $VERSION (Directory.Build.props)"
echo "Configuration: $CONFIGURATION"
echo "Output:        $OUTPUT"
echo "Pack:          $PACK"
echo
echo "Packages:"
for project in "${PACKABLE[@]}"; do
  printf '  %-24s %s\n' "$(read_tag PackageId "$project")" "${project#"$REPO_ROOT"/}"
done

# The guard is for bash 3.2, the bash of macOS: with set -u, it stops at an empty array.
if [[ ${#SKIPPED[@]} -gt 0 ]]; then
  echo
  echo "Not packable:"
  for project in "${SKIPPED[@]}"; do
    echo "  ${project#"$REPO_ROOT"/}"
  done
fi

# The changelog names the public contract, so each release needs a heading there.
escaped="$(printf '%s' "$VERSION" | sed 's/[.+]/\\&/g')"
if ! grep -qE "^## \[?${escaped}\]?([[:space:]]|$)" "$REPO_ROOT/CHANGELOG.md"; then
  echo
  echo "warning: CHANGELOG.md has no heading '## $VERSION'. Add the changes of this release to it."
fi

if [[ "$DRY_RUN" -eq 1 ]]; then
  echo
  echo "Dry run: nothing written."
  exit 0
fi

# Replace only the first <Version>, the one of the shared PropertyGroup.
VERSION="$VERSION" perl -0777 -pi -e 's{<Version>[^<]*</Version>}{"<Version>$ENV{VERSION}</Version>"}se' "$PROPS"

written="$(read_tag Version "$PROPS")"
if [[ "$written" != "$VERSION" ]]; then
  echo "error: failed to write <Version> into Directory.Build.props (found '${written:-<none>}')" >&2
  exit 1
fi

if [[ "$PACK" -ne 1 ]]; then
  echo
  echo "Skipping pack."
  exit 0
fi

mkdir -p "$OUTPUT"

echo
echo "Packing ${#PACKABLE[@]} project(s)..."

PACKED=()
for project in "${PACKABLE[@]}"; do
  package_id="$(read_tag PackageId "$project")"
  expected="$OUTPUT/$package_id.$VERSION.nupkg"

  # Delete a package of the same version first, so that an old one is not taken for a new one.
  rm -f "$expected"

  echo
  echo "==> $package_id"
  dotnet pack "$project" -c "$CONFIGURATION" -o "$OUTPUT"

  if [[ ! -f "$expected" ]]; then
    echo "error: expected package not produced: $expected" >&2
    exit 1
  fi
  PACKED+=("$expected")
done

echo
echo "Packed ${#PACKED[@]} package(s) into $OUTPUT:"
for package in "${PACKED[@]}"; do
  printf '  %-40s %s\n' "$(basename "$package")" "$(du -h "$package" | cut -f1)"
done
