# AudioCodes 3P Connector — Configuration Reference

The connector bridges an on-premise SBC (Session Border Controller) or PBX
(Private Branch Exchange) to the Microsoft Contact Center AI **Universal Connector
service**, which in turn connects to CCV2 / MCS AI agent.

---

## Quick-start profiles

Jump to the profile that matches your deployment, then use the reference
section below for fine-tuning.

| Profile | Scenario |
|---|---|
| [A — Active (via SBC)](#profile-a--active-via-sbc) | SBC routes calls **to us first**; AI agent answers, SIP REFER to transfer |
| [B — Active (via CUCM)](#profile-b--active-via-cucm) | CUCM routes calls to us instead of CVP/IVR; AI agent answers, REFER back to CUCM |

---

## Profile A — Active (via SBC)

The SBC routes certain DIDs (**Direct Inward Dial** numbers — the phone
numbers callers dial) directly to our connector instead of to CUCM.  Our
connector IS the call; the AI agent answers and talks to the caller.

```
Caller ──► SBC ──► This connector ──► Universal Connector ──► AI Agent
                         │
                         └── SIP REFER ──► SBC ──► CUCM ──► Agent queue
```

**SBC change required:** Change the dial plan / routing rule for the target
DIDs to point to `<connector-ip>:5060`.  No `+sip.srs` is needed; the SBC
routes by dial plan, not by SIPREC recorder discovery.

**Note:** CUCM (**Cisco Unified Communications Manager** — the internal PBX)
and UCCE (**Unified Contact Center Enterprise** — the call routing engine)
are not involved until the REFER is sent.  The agent gets the call but
Finesse (the agent desktop) will not automatically receive conversation
context from the AI agent unless a separate webhook is sent to the CRM before
the transfer.

### docker-compose settings

```yaml
Connector__CallerStreamIndex: "0"          # stream 0 = caller (always for active mode)

Connector__TransferTarget: "sip:<agent-queue-extension>@<sbc-ip>"
# e.g. "sip:2001@10.0.0.1" — where the SBC should route the caller after transfer
```

---

## Profile B — Active (via CUCM)

CUCM has a SIP trunk to our connector.  It routes calls for specific DIDs
to us instead of to CVP (**Customer Voice Portal** — Cisco's IVR platform).
Our connector acts as an IVR replacement.  This is the **lowest-risk**
active deployment because the SBC routing is completely unchanged.

```
Caller ──► SBC ──► CUCM ──► This connector ──► Universal Connector ──► AI Agent
                       │           │
            (SIP trunk)│           └── SIP REFER ──► CUCM ──► UCCE ──► Agent
                       │
            (unchanged routing for all other calls)
```

**CUCM changes required (no SBC change):**
1. Add a SIP trunk pointing to `<connector-ip>:5060`
2. Add a route pattern for the target DIDs via that trunk
3. Create a hunt group or CTI route point as the transfer target

**Advantage over Profile A:** Because the call entered through CUCM,
UCCE (**Unified Contact Center Enterprise** — the routing engine) is
involved from the start.  When we REFER back to CUCM's agent queue, UCCE
runs its routing scripts and Finesse shows the caller's phone number.

### docker-compose settings

```yaml
Connector__CallerStreamIndex: "0"          # always 0 for CUCM calls

Connector__TransferTarget: "sip:<queue-extension>@<cucm-ip>"
# e.g. "sip:3000@10.0.0.10" — the CUCM hunt group / CTI route point for agents
```

---

## Full configuration reference

### SIP signalling

| Setting | Default | Description |
|---|---|---|
| `Connector__SipTransport` | `tcp` | Transport protocol: `tcp` or `udp` |
| `Connector__SipPort` | `5060` | Port the connector listens on |
| `Connector__SipListenAddress` | `0.0.0.0` | Local IP to bind to. Leave blank or `0.0.0.0` to bind to all interfaces, or set to a specific IP |

### RTP media

| Setting | Default | Description |
|---|---|---|
| `Connector__RtpAdvertisedAddress` | *(auto-detect)* | IP address told to the SBC/CUCM in the SDP 200 OK so it knows where to send audio. Leave blank to auto-detect the primary network interface |
| `Connector__RtpPortRangeStart` | `20000` | Start of the UDP port range for RTP receivers |
| `Connector__RtpPortRangeEnd` | `30000` | End of the UDP port range |
| `Connector__RtpFirstPacketTimeoutMs` | `10000` | Milliseconds to wait for the first RTP packet after ACK before closing the session |
| `Connector__RtpInactivityTimeoutMs` | `30000` | Milliseconds of RTP silence before the session is considered dead |

### Transfer target

| Setting | Default | Description |
|---|---|---|
| `Connector__TransferTarget` | *(empty)* | SIP URI to REFER to when the AI agent signals `call.transfer` and the event carries no `transferDestination` in its `contextVariables`. E.g. `sip:agent-queue@cucm.example.com` |

### Caller stream

| Setting | Default | Description |
|---|---|---|
| `Connector__CallerStreamIndex` | `0` | 0-based index of the SDP stream carrying the caller's audio. Typically 0 (the SBC's primary offer stream). All other streams are rejected with port 0 / `a=inactive` in the SDP answer. |
| `Connector__AudioFormat` | `pcmu` | Audio codec sent in `media.chunk` to the Universal Connector. `pcmu` (G.711 µ-law, 8 kHz), `pcma` (G.711 A-law, 8 kHz), `pcm16k` (linear PCM, 16 kHz) |

### Universal Connector

| Setting | Default | Description |
|---|---|---|
| `Connector__UniversalServiceBaseUrl` | — | WebSocket base URL of the Universal Connector service, e.g. `wss://host:8443` |
| `Connector__UniversalServicePath` | `/connector/universal/api/v1/ws` | WebSocket path prefix |

### Authentication (Entra / Azure AD)

| Setting | Default | Description |
|---|---|---|
| `Connector__Auth__Enabled` | `true` | Set to `false` to skip token acquisition (local development / Universal Connector running with `EnableControllerAuth=false`) |
| `Connector__Auth__TenantId` | — | Entra tenant ID |
| `Connector__Auth__ClientId` | — | Application (client) ID |
| `Connector__Auth__ClientSecret` | — | Client secret (use this **or** `CertificatePath`, not both) |
| `Connector__Auth__CertificatePath` | — | Path to a PFX client certificate file |
| `Connector__Auth__Scope` | — | OAuth2 scope, e.g. `api://<universal-connector-app-id>/.default` |

### Omnichannel context

These values are forwarded to the Universal Connector in every `session.open`
`contextVariables` payload.

| Setting | Default | Description |
|---|---|---|
| `Connector__OrganizationId` | — | Dynamics 365 organisation ID (**required** by Universal Connector) |
| `Connector__ChannelId` | — | Voice channel setting ID (**required** by Universal Connector) |
| `Connector__StaticContextVariables` | `{}` | Additional key/value pairs merged into every `session.open` payload |
| `Connector__SipHeaderContextMapping` | `{}` | Maps SIP header names to context variable keys, e.g. `{ "X-Custom-Id": "customId" }` |

### Logging

| Setting | Default | Description |
|---|---|---|
| `Logging__LogLevel__Default` | `Information` | Set to `Debug` for verbose output including per-SIP-message and per-RTP-stream logs |
| `Logging__LogLevel__Microsoft` | `Warning` | Set to `Warning` to suppress framework noise |

