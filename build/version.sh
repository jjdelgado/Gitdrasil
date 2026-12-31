#!/usr/bin/env bash
# Works out the next version from the existing tags. Prints KEY=value lines (for $GITHUB_OUTPUT).
#
#   bash build/version.sh release              # merge to main:  1.0.4  (last release + 1; 1.0.0 if none)
#   bash build/version.sh rc|beta              # by hand:        1.0.5-rc.1, 1.0.5-rc.2, ... for the next release
#   bash build/version.sh none <branch> <run>  # test build:     1.0.5-ci.<branch>.<run>, no tag
#
# The release line (1.0) is GitdrasilRelease in Directory.Build.props. Needs the tags: fetch-depth 0 in CI.
set -euo pipefail
kind=${1:?release, rc, beta or none}
branch=${2:-}
run=${3:-0}
root=$(cd "$(dirname "$0")/.." && pwd)

line=$(sed -n 's:.*<GitdrasilRelease>\(.*\)</GitdrasilRelease>.*:\1:p' "$root/Directory.Build.props")
[[ "$line" =~ ^[0-9]+\.[0-9]+$ ]] || { echo "GitdrasilRelease must look like 1.0, not '$line'" >&2; exit 1; }
esc=${line//./\\.}

# Highest patch released on this line, from tags like v1.0.3 (pre-release tags are ignored here).
last=$(git -C "$root" tag -l "v$line.*" | sed -n "s/^v$esc\.\([0-9][0-9]*\)$/\1/p" | sort -n | tail -1)
next=$(( ${last:--1} + 1 ))
base="$line.$next"
previous=${last:+v$line.$last}
# The first release of a line follows the newest release of the lines before it.
[ -n "$previous" ] || previous=$({ git -C "$root" tag -l 'v*' | grep -E '^v[0-9]+\.[0-9]+\.[0-9]+$' || true; echo "v$base"; } \
  | sort -uV | grep -Fx -B1 "v$base" | sed '$d')

case "$kind" in
  release) version=$base ;;
  rc|beta)
    n=$(git -C "$root" tag -l "v$base-$kind.*" | sed -n "s/^v$esc\.$next-$kind\.\([0-9][0-9]*\)$/\1/p" | sort -n | tail -1)
    version="$base-$kind.$(( ${n:-0} + 1 ))" ;;
  none)
    slug=$(printf '%s' "$branch" | tr '[:upper:]' '[:lower:]' | sed 's/[^a-z0-9]\{1,\}/-/g; s/^-//' | cut -c1-40 | sed 's/-$//')
    version="$base-ci.${slug:-local}.$run" ;;
  *) echo "Unknown kind '$kind': use release, rc, beta or none" >&2; exit 1 ;;
esac

# Everything on the 0.x line is still beta, so even its releases are marked as pre-releases on GitHub.
prerelease=false
{ [ "$kind" != release ] || [ "${line%%.*}" = 0 ]; } && prerelease=true

echo "version=$version"
echo "file-version=$base.0"
echo "tag=$([ "$kind" = none ] || echo "v$version")"
echo "prerelease=$prerelease"
echo "previous-release=$previous"
