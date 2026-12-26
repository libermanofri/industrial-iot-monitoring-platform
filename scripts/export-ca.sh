#!/usr/bin/env bash
# Save the public certificate of the local CA, to trust it in a browser (see docs/SECURITY.md).
# This script never changes the trust store of this computer.
source "$(dirname "$0")/lib.sh"
target="${1:-iiot-local-ca.crt}"
compose exec -T frontend cat /run/credentials/ca.crt > "$target"
echo "Saved the CA certificate to $target"
echo "SHA-256 fingerprint: $(python3 -c 'import hashlib,ssl,sys; h=hashlib.sha256(ssl.PEM_cert_to_DER_cert(open(sys.argv[1]).read())).hexdigest().upper(); print(":".join(h[i:i+2] for i in range(0,64,2)))' "$target")"
