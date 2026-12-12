# Security Policy

## Supported versions

Security fixes are prepared for the current default branch. No older release or branch is guaranteed to receive
security updates unless a maintained release is explicitly announced.

## Reporting a vulnerability

Please do not report suspected vulnerabilities in a public issue or pull request. Use GitHub's private vulnerability
reporting feature for this repository when it is available. If private reporting is unavailable, contact the repository
maintainer through a non-public channel rather than publishing exploit details.

Include the affected commit or image tag/digest, the component and configuration involved, the impact, and concise
reproduction steps. Do not include real household documents, personal data, passwords, tokens, or other secrets.

There is currently no published response-time or coordinated-disclosure SLA. Please allow maintainers time to
investigate and coordinate a fix before public disclosure.

## Deployment note

LocalDMS is intended for a trusted local network. The default Compose configuration uses HTTP and publishes the web
service on all host interfaces; it is not intended for direct, unprotected Internet exposure. Use a VPN for remote
access or a properly configured TLS reverse proxy.
