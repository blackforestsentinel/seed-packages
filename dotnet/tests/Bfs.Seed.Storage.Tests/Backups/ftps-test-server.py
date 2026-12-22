"""A local FTPS server for the tests of the FTPS repository: explicit TLS required on control and data connections,
a self-signed certificate for localhost, one user. Everything stays below the folder of this script (copy it to a
scratch folder first). Needs: pip install --target ./pylib pyftpdlib pyopenssl. Usage: python -I ftps-test-server.py [port],
then run the tests with SENTINEL_STORAGE_FTPS=127.0.0.1:<port>."""
import datetime, ipaddress, os, sys
HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, "pylib"))
from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import rsa
from cryptography.x509.oid import NameOID
from pyftpdlib.authorizers import DummyAuthorizer
from pyftpdlib.handlers import TLS_FTPHandler
from pyftpdlib.servers import FTPServer

port = int(sys.argv[1]) if len(sys.argv) > 1 else 2121
root = os.path.join(HERE, "root")
os.makedirs(root, exist_ok=True)
pem = os.path.join(HERE, "server.pem")
if not os.path.exists(pem):
    key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
    name = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, "localhost")])
    now = datetime.datetime.now(datetime.timezone.utc)
    cert = (x509.CertificateBuilder().subject_name(name).issuer_name(name).public_key(key.public_key())
            .serial_number(x509.random_serial_number()).not_valid_before(now - datetime.timedelta(days=1))
            .not_valid_after(now + datetime.timedelta(days=30))
            .add_extension(x509.SubjectAlternativeName([x509.DNSName("localhost"), x509.IPAddress(ipaddress.ip_address("127.0.0.1"))]), critical=False)
            .sign(key, hashes.SHA256()))
    with open(pem, "wb") as f:
        f.write(key.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.TraditionalOpenSSL, serialization.NoEncryption()))
        f.write(cert.public_bytes(serialization.Encoding.PEM))

authorizer = DummyAuthorizer()
authorizer.add_user("backup", "local-test-only", root, perm="elradfmwMT")
handler = TLS_FTPHandler
handler.certfile = pem
handler.authorizer = authorizer
handler.tls_control_required = True
handler.tls_data_required = True
handler.passive_ports = range(60100, 60160)
server = FTPServer(("127.0.0.1", port), handler)
server.max_cons = 64
print(f"FTPS test server on 127.0.0.1:{port}, root {root}", flush=True)
server.serve_forever()
