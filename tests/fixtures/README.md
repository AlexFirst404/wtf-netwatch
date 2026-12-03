`localhost-cert.pem` and `localhost-key.pem` are a deliberately untrusted,
public test certificate/key pair for the loopback TLS regression fixture.
They identify no real service and must never be used outside these tests.
The test verifies that the application rejects the untrusted certificate;
it never installs a certificate into the operating system trust store.
