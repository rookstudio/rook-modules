#!/usr/bin/env bash
# Produce the release transport of the signed recipe-pack feed.
#
# The feed is signed data, not a module package, but it is admitted by the launcher through the
# module publisher keys. This script therefore refuses any key whose public half is not the
# embedded official module anchor, delegates the feed bytes to publish-pack-feed.py, verifies the
# detached signature and every indexed digest, and only then writes the deterministic archive and
# its digest that the release workflow attaches.
#
# Usage: scripts/package-pack-feed.sh --tag <release-tag> [--key <p256.pem>] [--out <dir>]
#                                    [--packs <dir>] [--anchor <sha256>]
#
# --key defaults to RL_MODULE_SIGNING_KEY. --packs defaults to the tracked recipe packs. --out must
# end in recipe-packs so the archive layout is stable; --anchor exists for rotation drills and the
# gate self-test only and must not be set for a release.
set -euo pipefail
cd "$(dirname "$0")/.."

MODULE_ANCHOR=6d5a2a4fbd0c2f906949a73f08bf959bc15a1f64de37a50506132a61b389fe38
PACKS=modules/Re.Module.Recipes/packs

usage() {
  printf 'Usage: %s --tag <release-tag> [--key <p256.pem>] [--out <dir>] [--packs <dir>] [--anchor <sha256>]\n' \
    "$0" >&2
}

fail() {
  printf 'package-pack-feed: %s\n' "$1" >&2
  exit 1
}

tag=
key=${RL_MODULE_SIGNING_KEY:-}
out=artifacts/recipe-packs
anchor=$MODULE_ANCHOR
while [ $# -gt 0 ]; do
  case "$1" in
    --tag)
      [ $# -ge 2 ] || { usage; exit 2; }
      tag=$2
      shift 2
      ;;
    --tag=*)
      tag=${1#*=}
      shift
      ;;
    --key)
      [ $# -ge 2 ] || { usage; exit 2; }
      key=$2
      shift 2
      ;;
    --key=*)
      key=${1#*=}
      shift
      ;;
    --out)
      [ $# -ge 2 ] || { usage; exit 2; }
      out=$2
      shift 2
      ;;
    --out=*)
      out=${1#*=}
      shift
      ;;
    --packs)
      [ $# -ge 2 ] || { usage; exit 2; }
      PACKS=$2
      shift 2
      ;;
    --packs=*)
      PACKS=${1#*=}
      shift
      ;;
    --anchor)
      [ $# -ge 2 ] || { usage; exit 2; }
      anchor=$2
      shift 2
      ;;
    --anchor=*)
      anchor=${1#*=}
      shift
      ;;
    --help|-h)
      usage
      exit 0
      ;;
    *)
      printf 'package-pack-feed: unknown argument %s\n' "$1" >&2
      usage
      exit 2
      ;;
  esac
done

[ -n "$tag" ] || { usage; exit 2; }
printf '%s' "$tag" | grep -Eq '^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$' || {
  fail "tag '$tag' is not a safe release-file component"
}
[ -n "$key" ] && [ -f "$key" ] || {
  fail 'a P-256 private key is required (--key or RL_MODULE_SIGNING_KEY)'
}
[ "$(basename "$out")" = recipe-packs ] || {
  fail "output directory '$out' must be named recipe-packs so the archive layout is stable"
}
printf '%s' "$anchor" | grep -Eq '^[0-9a-f]{64}$' || fail "anchor '$anchor' is not a SHA-256"
mkdir -p "$(dirname "$out")"
case "$(realpath "$key")" in
  "$(realpath "$out" 2>/dev/null || printf '%s/%s' "$(realpath "$(dirname "$out")")" "$(basename "$out")")"/*)
    fail 'the signing key must not live inside the feed output'
    ;;
esac

for tool in openssl python3 sha256sum tar jq; do
  command -v "$tool" >/dev/null || fail "$tool is required"
done

scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
public="$scratch/public.pem"

openssl pkey -in "$key" -pubout -out "$public" 2>/dev/null \
  || fail "could not derive a public key from $key"
openssl pkey -pubin -in "$public" -text -noout 2>/dev/null \
  | grep -q 'prime256v1' \
  || fail 'the signing key is not an ECDSA P-256 key'
fingerprint=$(openssl pkey -pubin -in "$public" -pubout 2>/dev/null | sha256sum | awk '{print $1}')
[ "$fingerprint" = "$anchor" ] || {
  fail "public key fingerprint $fingerprint does not match the module anchor $anchor"
}

python3 scripts/publish-pack-feed.py \
  --packs "$PACKS" \
  --out "$out" \
  --key "$key" \
  --force

[ -s "$out/index.json" ] || fail "$out/index.json is missing"
[ -s "$out/index.sig" ] || fail "$out/index.sig is missing"

base64 -d "$out/index.sig" >"$scratch/index.sig" 2>/dev/null \
  || fail "$out/index.sig is not base64"
openssl dgst -sha256 -verify "$public" -signature "$scratch/index.sig" "$out/index.json" \
  >/dev/null 2>&1 \
  || fail "$out/index.sig does not verify over the exact index bytes"

jq -r '.packs[] | "\(.sha256)  \(.file)"' "$out/index.json" \
  | (cd "$out" && sha256sum --check --status -) \
  || fail 'one or more pack digests do not match the signed index'

if grep -R -I -l -- 'PRIVATE KEY' "$out" >/dev/null 2>&1; then
  fail "the feed output contains private key material"
fi

archive="$(dirname "$out")/recipe-packs-$tag.tar.gz"
digest="$archive.sha256"
rm -f "$archive" "$digest"
tar --sort=name --mtime='@0' --owner=0 --group=0 --numeric-owner \
  -C "$(dirname "$out")" -czf "$archive" "$(basename "$out")"
[ -s "$archive" ] || fail "archive $archive is empty"

if tar -xzOf "$archive" | grep -- 'PRIVATE KEY' >/dev/null; then
  rm -f "$archive"
  fail 'the feed archive contains private key material'
fi

hash=$(sha256sum "$archive" | awk '{print $1}')
printf '%s  %s\n' "$hash" "$(basename "$archive")" >"$digest"
(cd "$(dirname "$archive")" && sha256sum --check --status "$(basename "$digest")") \
  || fail "digest file $digest does not match $archive"

printf 'feed: %s\n' "$out"
printf 'archive: %s\n' "$archive"
printf 'digest: %s (%s)\n' "$digest" "$hash"
