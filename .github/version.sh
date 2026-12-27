#!/usr/bin/env bash
# Versionado semántico a partir de Conventional Commits (https://www.conventionalcommits.org/es).
#
#   version.sh next           escribe el tag de la siguiente versión, o nada si no hay que publicarla
#   version.sh check <rango>  falla si algún commit del rango no sigue el formato
#
# Los commits de merge no cuentan: cuentan los que traen.
set -euo pipefail

types='feat|fix|perf|refactor|docs|test|build|ci|chore|style|revert'

next() {
  local last range log major minor patch
  # La versión más alta del repositorio, no la del commit: así, repetir una ejecución antigua no
  # vuelve a publicar una versión que ya existe.
  last=$(git tag --list 'v*' --sort=-version:refname | grep -E '^v[0-9]+\.[0-9]+\.[0-9]+$' | head -n 1 || true)
  if [ -z "$last" ]; then
    echo v1.0.0
    return
  fi
  range="$last..HEAD"
  log=$(git log --no-merges --format=%B "$range")
  IFS=. read -r major minor patch <<< "${last#v}"
  if grep -qE "^($types)(\([^()]+\))?!: |^BREAKING[ -]CHANGE: " <<< "$log"; then
    echo "v$((major + 1)).0.0"
    return
  fi
  log=$(git log --no-merges --format=%s "$range")
  if grep -qE '^feat(\([^()]+\))?: ' <<< "$log"; then
    echo "v$major.$((minor + 1)).0"
  elif grep -qE '^(fix|perf|revert)(\([^()]+\))?: ' <<< "$log"; then
    echo "v$major.$minor.$((patch + 1))"
  fi
}

check() {
  local bad
  bad=$(git log --no-merges --format='%h %s' "$1" | grep -vE "^[0-9a-f]+ ($types)(\([^()]+\))?!?: [^ ]" || true)
  if [ -n "$bad" ]; then
    echo "Estos commits no siguen el formato «tipo: descripción» (tipos: ${types//|/, }):" >&2
    echo "$bad" >&2
    return 1
  fi
}

case "${1:-}" in
  next) next ;;
  check) check "${2:?falta el rango de commits}" ;;
  *) echo "Uso: $0 next | check <rango>" >&2; exit 2 ;;
esac
