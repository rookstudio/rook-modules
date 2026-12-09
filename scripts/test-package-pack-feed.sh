#!/usr/bin/env bash
# Offline self-test for scripts/package-pack-feed.sh. It generates a throwaway P-256 key, publishes
# a tiny fixture feed through the real producer (with a test anchor), and checks the transport the
# release workflow attaches: exact tar layout, signature, indexed digests, digest file, deterministic
# bytes and the absence of key material. It also proves the producer refuses a key that does not
# match the official module anchor.
set -euo pipefail
cd "$(dirname "$0")/.."

fail() {
  printf 'test-package-pack-feed: %s\n' "$1" >&2
  exit 1
}

for tool in openssl python3 sha256sum tar jq base64; do
  command -v "$tool" >/dev/null || fail "$tool is required"
done

scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

key="$scratch/key.pem"
openssl ecparam -name prime256v1 -genkey -noout -out "$key" 2>/dev/null \
  || fail 'could not generate a P-256 test key'
openssl pkey -in "$key" -pubout -out "$scratch/public.pem" 2>/dev/null \
  || fail 'could not derive the test public key'
anchor=$(openssl pkey -pubin -in "$scratch/public.pem" -pubout | sha256sum | awk '{print $1}')
[ -n "$anchor" ] || fail 'could not compute the test fingerprint'

packs="$scratch/packs"
mkdir -p "$packs"
cat >"$packs/fixture.json" <<'JSON'
{
  "id": "fixture",
  "version": "1.2.3",
  "game": { "storageKey": "fixture" }
}
JSON

out="$scratch/artifacts/recipe-packs"
./scripts/package-pack-feed.sh --tag test-v1 --key "$key" --out "$out" --packs "$packs" --anchor "$anchor" \
  >/dev/null || fail 'the producer failed for a matching key'

archive="$scratch/artifacts/recipe-packs-test-v1.tar.gz"
digest="$archive.sha256"
[ -s "$out/index.json" ] || fail 'index.json was not written'
[ -s "$out/index.sig" ] || fail 'index.sig was not written'
[ -f "$out/fixture.json" ] || fail 'the fixture pack was not copied'
[ -s "$archive" ] || fail 'the feed archive was not written'
[ -s "$digest" ] || fail 'the feed digest was not written'

expected_layout=$(mktemp)
actual_layout=$(mktemp)
trap 'rm -rf "$scratch" "$expected_layout" "$actual_layout"' EXIT
cat >"$expected_layout" <<'LAYOUT'
recipe-packs/
recipe-packs/fixture.json
recipe-packs/index.json
recipe-packs/index.sig
LAYOUT
tar -tzf "$archive" | LC_ALL=C sort >"$actual_layout"
diff -u "$expected_layout" "$actual_layout" >/dev/null \
  || fail "unexpected archive layout: $(tr '\n' ' ' <"$actual_layout")"

base64 -d "$out/index.sig" >"$scratch/index.sig" 2>/dev/null \
  || fail 'index.sig is not base64'
openssl dgst -sha256 -verify "$scratch/public.pem" -signature "$scratch/index.sig" \
  "$out/index.json" >/dev/null 2>&1 \
  || fail 'the feed signature does not verify'

jq -e '.schema == 1 and (.packs | length) == 1' "$out/index.json" >/dev/null \
  || fail 'the index does not describe exactly one schema-1 pack'
jq -e '.packs[0].id == "fixture" and .packs[0].version == "1.2.3"
  and .packs[0].file == "fixture.json"' "$out/index.json" >/dev/null \
  || fail 'the index entry does not describe the fixture pack'
jq -r '.packs[] | "\(.sha256)  \(.file)"' "$out/index.json" \
  | (cd "$out" && sha256sum --check --status -) \
  || fail 'the indexed digest does not match the pack bytes'

expected_hash=$(sha256sum "$archive" | awk '{print $1}')
expected_line="$expected_hash  recipe-packs-test-v1.tar.gz"
[ "$(cat "$digest")" = "$expected_line" ] || fail 'the digest file does not name the archive hash'
(cd "$scratch/artifacts" && sha256sum --check --status "$(basename "$digest")") \
  || fail 'the digest file does not verify'

if grep -R -I -l -- 'PRIVATE KEY' "$out" >/dev/null 2>&1; then
  fail 'private key material leaked into the feed directory'
fi
if tar -xzOf "$archive" | grep -- 'PRIVATE KEY' >/dev/null; then
  fail 'private key material leaked into the archive'
fi
if tar -tzf "$archive" | grep -- 'key\.pem' >/dev/null; then
  fail 'the archive contains the signing key file'
fi

# Archiving the same verified feed directory twice must produce byte-identical bytes, so a release
# can rebuild the transport without a timestamp or ownership leak. (The detached ECDSA signature is
# randomized per publish, so determinism is a property of the archive step, not of re-signing.)
tar --sort=name --mtime='@0' --owner=0 --group=0 --numeric-owner \
  -C "$(dirname "$out")" -czf "$scratch/repro.tar.gz" recipe-packs
[ "$(sha256sum "$scratch/repro.tar.gz" | awk '{print $1}')" = "$expected_hash" ] \
  || fail 'the archive is not deterministic for the same feed directory'

# The embedded module anchor is the default. A throwaway key must be refused, which keeps the
# release path from publishing a feed the launcher's module trust cannot admit.
if ./scripts/package-pack-feed.sh --tag test-v1 --key "$key" \
    --out "$scratch/rejected/recipe-packs" >/dev/null 2>&1; then
  fail 'the producer accepted a key that does not match the module anchor'
fi

printf 'package-pack-feed self-test passed\n'
