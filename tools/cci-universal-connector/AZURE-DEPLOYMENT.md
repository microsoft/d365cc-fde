# Deploy the CCI Universal Connector adapter in Azure

This procedure deploys the adapter on a customer-managed Azure Linux VM behind
the customer's existing SBC.

## 1. Architecture

```text
Customer SBC
  | private SIP 5060 and RTP 20000-30000
  v
Azure Linux VM running the adapter container
  | outbound HTTPS 443
  v
Microsoft Entra + CCI Universal Connector
```

Keep the VM private when the SBC can reach it through ExpressRoute, VPN, VNet
peering or another private path.

## 2. Azure prerequisites

- Azure subscription and resource group.
- VNet and subnet reachable from the SBC.
- Ubuntu 22.04 or later VM sized for the expected concurrent calls.
- Customer-approved administration path such as Azure Bastion.
- NSG rules restricted to:
  - SIP TCP or UDP 5060 from the SBC addresses.
  - RTP UDP 20000-30000 from the SBC media addresses.
  - Management traffic only from approved administration ranges.
- Outbound TCP 443 to Microsoft Entra and the Universal Connector hostname.
- Optional Key Vault for the client certificate or secret.

Do not expose SIP, RTP or SSH to `0.0.0.0/0`.

## 3. Create the VM

Example Azure CLI commands:

```bash
az login --tenant <customer-tenant-id>
az account set --subscription <customer-subscription-id>

az group create \
  --name rg-cci-universal-connector \
  --location eastus

az vm create \
  --resource-group rg-cci-universal-connector \
  --name vm-cci-universal-connector \
  --image Ubuntu2204 \
  --size Standard_D4s_v5 \
  --admin-username azureadmin \
  --generate-ssh-keys \
  --vnet-name <existing-vnet> \
  --subnet <existing-subnet> \
  --public-ip-address ""
```

Apply the customer's NSG, routing, DNS and egress controls before placing calls.

## 4. Install Docker

On the VM:

```bash
sudo apt-get update
sudo apt-get install -y ca-certificates curl
sudo install -m 0755 -d /etc/apt/keyrings
sudo curl -fsSL https://download.docker.com/linux/ubuntu/gpg \
  -o /etc/apt/keyrings/docker.asc
sudo chmod a+r /etc/apt/keyrings/docker.asc

echo \
  "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/ubuntu \
  $(. /etc/os-release && echo "$VERSION_CODENAME") stable" |
  sudo tee /etc/apt/sources.list.d/docker.list >/dev/null

sudo apt-get update
sudo apt-get install -y docker-ce docker-ce-cli containerd.io \
  docker-buildx-plugin docker-compose-plugin git
sudo usermod -aG docker "$USER"
```

Sign out and reconnect after changing Docker group membership.

## 5. Download and configure

```bash
git clone https://github.com/microsoft/d365cc-fde.git
cd d365cc-fde/tools/cci-universal-connector
cp docker-compose.yml docker-compose.customer.yml
```

Edit `docker-compose.customer.yml` and replace every `YOUR-*` placeholder.

Required values are supplied during Universal Connector onboarding:

- Universal Connector hostname
- Organization ID
- Channel ID
- Entra tenant ID
- Client ID
- OAuth scope

Set the adapter private address for both `Connector__SipListenAddress` and
`Connector__RtpAdvertisedAddress`.

## 6. Configure authentication

For certificate authentication:

1. Generate a customer-owned certificate.
2. Upload the public certificate to the Entra application.
3. Retrieve the PFX securely from Key Vault or the approved secret system.
4. Store it outside source control with permissions limited to the deployment
   operator and container runtime.
5. Mount it read-only at `/certs/connector.pfx`.

Do not use the sample repository to store credential material.

## 7. Build and start

```bash
docker compose -f docker-compose.customer.yml build
docker compose -f docker-compose.customer.yml up -d
docker compose -f docker-compose.customer.yml logs -f
```

Confirm that the adapter:

- Binds to the configured SIP address and port.
- Allocates the configured RTP range.
- Acquires an Entra token without logging the token value.
- Connects to the Universal Connector without HTTP 401 or 404 errors.

## 8. Configure the SBC

1. Add the VM private IP as a SIP peer.
2. Route selected test DIDs to the peer.
3. Match the configured PCMU or PCMA codec.
4. Configure RTP UDP 20000-30000.
5. Enable RFC 4733 DTMF.
6. Preserve ANI, DNIS and required User-to-User data.
7. Enable SIP OPTIONS monitoring.
8. Permit REFER from the adapter only when transfer is required.

## 9. Acceptance testing

Place a non-production test call and verify:

- SIP signaling completes.
- `session.opened` is received.
- Audio works in both directions.
- Silence and mute do not close the session.
- DTMF and barge-in work.
- BYE releases SIP, RTP and WebSocket state.
- Reconnect preserves the call session.
- Approved transfer completes and unapproved transfer is rejected.

## 10. Production checklist

- Dependency and container vulnerability scanning.
- SBC interoperability certification.
- Peak concurrent-call and calls-per-second testing.
- Monitoring for SIP status, RTP loss/jitter and WebSocket failures.
- High availability and failure-domain design.
- Image update and rollback procedure.
- Certificate rotation.
- Backup of configuration without credential material.
- Documented operations and incident ownership.

