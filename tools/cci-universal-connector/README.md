# CCI Universal Connector SIP/RTP Adapter

A vendor-neutral C# reference implementation that connects an existing SBC,
including AudioCodes, to the Microsoft CCI Universal Connector.

```text
Carrier / PSTN
      |
      | SIP + RTP
      v
Customer SBC
      |
      | private SIP + G.711 RTP
      v
CCI Universal Connector SIP/RTP Adapter
      |
      | WSS + Entra Bearer token + Activity Protocol
      v
Microsoft Universal Connector -> AI agent
```

The adapter is not a replacement for the customer SBC. AudioCodes or another
SBC continues to provide carrier connectivity, topology hiding, normalization,
TLS/SRTP, availability, admission control and fraud protection.

## What the sample implements

- SIP TCP or UDP listener for calls routed from the customer SBC.
- SDP negotiation and RTP send/receive.
- G.711 PCMU or PCMA media bridging.
- Universal Connector `session.open` and continuous `media.chunk` streaming.
- AI audio pacing back to the caller.
- RFC 4733 DTMF forwarding.
- Barge-in handling.
- WebSocket reconnect with session continuity.
- `call.end` to SIP BYE.
- `call.transfer` to SIP REFER with optional User-to-User data.
- Docker packaging for Linux deployment.

## Technology

- C# and .NET 9 Worker Service
- SIPSorcery for SIP/SDP message handling
- Microsoft.Identity.Client for Entra application authentication
- Docker Compose for deployment

## Prerequisites

- Universal Connector onboarding values:
  - Service hostname
  - Organization ID
  - Channel ID
  - Entra tenant ID
  - Client application ID and approved credential
  - OAuth scope
- Linux host or Azure Linux VM with Docker and Docker Compose.
- Private network connectivity from the SBC.
- SIP and RTP source ranges for firewall restrictions.
- Customer-owned certificate or client secret. No credentials are included.

## Download

Clone the repository and enter the tool directory:

```bash
git clone https://github.com/microsoft/d365cc-fde.git
cd d365cc-fde/tools/cci-universal-connector
```

## Build

```bash
docker compose build
```

For a local source build:

```bash
dotnet restore src/AudioCodes3pConnector/AudioCodes3pConnector.csproj
dotnet build src/AudioCodes3pConnector/AudioCodes3pConnector.csproj
```

## Configure

Copy `docker-compose.yml` to an environment-specific file and replace every
`YOUR-*` placeholder.

Minimum settings:

```yaml
Connector__SipTransport: "tcp"
Connector__SipListenAddress: "<adapter-private-ip>"
Connector__RtpAdvertisedAddress: "<adapter-private-ip>"
Connector__RtpPortRangeStart: "20000"
Connector__RtpPortRangeEnd: "30000"
Connector__AudioFormat: "pcmu"

Connector__UniversalServiceBaseUrl: "wss://<universal-connector-host>"
Connector__UniversalServicePath: "/connector/universal/api/v1/ws"

Connector__Auth__Enabled: "true"
Connector__Auth__TenantId: "<tenant-id>"
Connector__Auth__ClientId: "<client-id>"
Connector__Auth__CertificatePath: "/certs/connector.pfx"
Connector__Auth__Scope: "<scope-provided-during-onboarding>"

Connector__OrganizationId: "<organization-id>"
Connector__ChannelId: "<channel-id>"
Connector__TransferTarget: "sip:<queue>@<sbc-or-pbx>"
```

The configured `AudioFormat` must match the codec negotiated with the SBC.
Use `pcmu` or `pcma` for a no-transcoding G.711 path.

See [CONFIGURATION.md](./CONFIGURATION.md) for all settings and supported SBC/CUCM
routing profiles.

## Credentials

Use a customer-owned Entra credential:

1. Create a certificate or client secret according to customer policy.
2. Upload the public certificate to the Entra application when using certificate
   authentication.
3. Store the PFX in Key Vault or another approved secret store.
4. Mount it at runtime as `/certs/connector.pfx`.

Never commit or distribute PFX, PEM, key, password, client-secret or token files.

## Run

```bash
docker compose up -d
docker compose logs -f audiocodes-3p-connector
```

## Configure the SBC

The exact object names vary by vendor and firmware:

1. Create a private SIP peer to the adapter IP and port 5060.
2. Route only approved AI-agent DIDs to that peer.
3. Offer the configured G.711 codec with 20 ms packetization.
4. Permit the configured bidirectional RTP range.
5. Use RFC 4733 DTMF.
6. Preserve ANI, DNIS and required User-to-User headers.
7. Disable SIP ALG between the SBC and adapter.
8. Configure SIP OPTIONS or equivalent health monitoring.
9. Accept REFER only from the adapter and apply transfer/fraud policy.

For AudioCodes this generally maps to an IP Group/Proxy Set for the adapter, an
IP-to-IP routing rule for selected DIDs, a matching Coder Group, RFC 4733
telephone events and restricted IP media rules.

## Deploy to Azure

Follow [AZURE-DEPLOYMENT.md](./AZURE-DEPLOYMENT.md) for customer Azure networking,
VM, credential, Docker and acceptance-test steps.

## Acceptance tests

Verify:

1. SIP INVITE and answer.
2. Universal Connector `session.opened`.
3. Two-way caller and AI audio.
4. Silence continuity.
5. Barge-in.
6. DTMF.
7. BYE cleanup.
8. WebSocket reconnect.
9. Approved REFER transfer.
10. Rejection of unauthorized transfer destinations.

## Support and production readiness

This repository provides reference implementation sample code under the
repository's MIT license. It is not an AudioCodes product and is not a supported
Microsoft production connector.

Complete customer security review, interoperability testing, dependency scanning,
load testing, monitoring, high availability, backup, rollback and operational
ownership before routing production calls.

