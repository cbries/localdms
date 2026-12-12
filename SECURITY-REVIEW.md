# Defensive Security Review

This review is limited to repository-inspected configuration and code. It does not represent a penetration test or
certification.

| # | Severity | File | Lines | Vulnerability | Confidence |
|---|----------|------|-------|---------------|------------|
| 1 | 🟠 HIGH | src/Dms.Web/Program.cs; docker-compose.yml | 49; 111-112 | Default HTTP exposure on all host interfaces, with the authentication cookie using a request-dependent secure policy | 8/10 |
| 2 | 🟡 MEDIUM | src/Dms.Infrastructure/Ai/OllamaClient.cs | 226-232; 300-308; 487-491 | Document-derived prompts and embedding text can be sent to a remote HTTP Ollama endpoint without transport encryption | 9/10 |

## Findings

### 1. Default network exposure

The default Compose port mapping publishes the web service on all host interfaces. Authentication cookies use
`SecurePolicy.SameAsRequest`, so they are not forced to HTTPS when HTTP is used. The intended deployment should use
loopback-only binding, a VPN, or a properly configured TLS reverse proxy.

Recommended follow-up:

- default the Compose binding to loopback or make the network mode explicit during installation;
- require HTTPS for remote network access;
- document proxy/trusted-header behavior.

### 2. Remote Ollama transport

The Ollama client accepts HTTP endpoints, including non-loopback addresses, and sends prompts and embedding input to
the configured endpoint. Plain HTTP is suitable only for a trusted local transport or protected network segment.

Recommended follow-up:

- require HTTPS or a protected tunnel/VPN for non-loopback Ollama endpoints;
- add configuration validation and an explicit runtime warning;
- avoid sending document text over untrusted networks.
