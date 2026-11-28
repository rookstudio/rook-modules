# Security policy

Report vulnerabilities privately through GitHub's private vulnerability reporting rather than a
public issue. Include the module id/version, launcher version, platform and reproduction steps.

Account-provider modules are trusted in-process startup code. Manifest signatures and digests
control admission, but they are not a sandbox. Never include credentials, tokens or private keys in
a report or a package. The launcher trust model is documented in
[`rook/docs/security.md`](https://github.com/rookstudio/rook/blob/main/docs/security.md).
