# Deploying MLADesk.Server + coturn on a free cloud VPS

This guide uses an **Oracle Cloud Free Tier** Ubuntu VM, Docker Compose, Caddy for automatic TLS, and coturn for TURN relaying. The same steps work on any Linux VPS with a public IPv4 address.

## 1. What you need

- A Linux VM with a public IPv4 address (Oracle Cloud Always Free Ampere A1 or AMD Micro is enough).
- A DNS name such as `desk.example.com` with an **A record** pointing to the VM's public IP.
- Inbound firewall rules for:

| Port | Protocol | Purpose |
|---|---|---|
| 22 | TCP | SSH (restrict to your own IP) |
| 80 | TCP | Caddy HTTP challenge / redirect |
| 443 | TCP | `wss://desk.example.com/ws` |
| 3478 | TCP + UDP | coturn STUN/TURN |
| 49160-49200 | UDP | coturn relay media range |

Open these in **both** the Oracle Cloud VCN Security List / Network Security Group **and** the VM firewall.

## 2. Create the VM and open ports

1. Create an Ubuntu 22.04 or 24.04 instance in Oracle Cloud.
2. Note the **public IP** and the **private IP** shown in the instance details.
3. Add the ingress rules above to the subnet's Security List (or NSG).
4. SSH into the VM and open the OS firewall:

```bash
sudo iptables -I INPUT 6 -m state --state NEW -p tcp --dport 80 -j ACCEPT
sudo iptables -I INPUT 6 -m state --state NEW -p tcp --dport 443 -j ACCEPT
sudo iptables -I INPUT 6 -m state --state NEW -p tcp --dport 3478 -j ACCEPT
sudo iptables -I INPUT 6 -m state --state NEW -p udp --dport 3478 -j ACCEPT
sudo iptables -I INPUT 6 -m state --state NEW -p udp --dport 49160:49200 -j ACCEPT
sudo netfilter-persistent save
```

If `ufw` is active instead, allow the same ports with `sudo ufw allow ...` and `sudo ufw reload`.

## 3. Install Docker

```bash
sudo apt-get update
sudo apt-get install -y ca-certificates curl gnupg
sudo install -m 0755 -d /etc/apt/keyrings
curl -fsSL https://download.docker.com/linux/ubuntu/gpg | sudo gpg --dearmor -o /etc/apt/keyrings/docker.gpg
sudo chmod a+r /etc/apt/keyrings/docker.gpg
echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.gpg] https://download.docker.com/linux/ubuntu $(. /etc/os-release && echo "$VERSION_CODENAME") stable" | sudo tee /etc/apt/sources.list.d/docker.list >/dev/null
sudo apt-get update
sudo apt-get install -y docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
sudo usermod -aG docker "$USER"
newgrp docker
```

## 4. Upload and configure MLADesk

From your development machine, copy the repository (or at least `Dockerfile`, `MLADesk.Server/`, `Shared/`, and `deploy/`) to the VM. For example, from the repository root:

```powershell
scp -r . ubuntu@YOUR_VM_IP:/home/ubuntu/mladesk
```

On the VM:

```bash
cd /home/ubuntu/mladesk/deploy
cp .env.example .env
nano .env
```

Set:

```dotenv
MLADESK_DOMAIN=desk.example.com
TURN_USER=mladesk
TURN_PASSWORD=a-long-random-password
TURN_EXTERNAL_IP=YOUR_PUBLIC_IP
TURN_PRIVATE_IP=YOUR_PRIVATE_IP
```

For a VPS where the public IP is attached directly to the NIC, set `TURN_EXTERNAL_IP` and `TURN_PRIVATE_IP` to the same address.

Start everything:

```bash
docker compose up -d --build
docker compose ps
docker compose logs -f signaling
```

Caddy obtains a Let's Encrypt certificate automatically once DNS points at the VM and ports 80/443 are reachable.

## 5. Verify

```bash
curl https://desk.example.com/health
```

Expected response includes `"status":"ok"` and `"service":"MLADesk.Server"`.

Check the signaling endpoint from a browser or WebSocket client at `wss://desk.example.com/ws`. A plain HTTP GET should return the JSON service description.

Check coturn is listening:

```bash
sudo ss -lunpt | grep -E '3478|49160'
```

## 6. Point MLADesk.exe at your server

The portable client embeds its defaults in `MLADesk.Client/AppConfig.cs`. Before running `Publish.bat`, set:

```csharp
public const string SignalingUrl = "wss://desk.example.com/ws";

public const bool TurnEnabled = true;
public static readonly string[] TurnUrls =
{
    "turn:desk.example.com:3478?transport=udp",
    "turn:desk.example.com:3478?transport=tcp"
};
public const string TurnUsername = "mladesk";
public const string TurnCredential = "a-long-random-password";
```

Then run `Publish.bat` and send `Release_Portable\MLADesk.exe` to users. No configuration file is needed on their PCs.

You can also override the embedded values at runtime without rebuilding:

```powershell
$env:MLADESK_SIGNALING_URL = "wss://desk.example.com/ws"
$env:MLADESK_TURN_ENABLED = "true"
$env:MLADESK_TURN_URL = "turn:desk.example.com:3478?transport=udp,turn:desk.example.com:3478?transport=tcp"
$env:MLADESK_TURN_USERNAME = "mladesk"
$env:MLADESK_TURN_CREDENTIAL = "a-long-random-password"
.\MLADesk.exe
```

Set `MLADESK_FORCE_RELAY=true` only when you want to force all media through TURN (for example on a network that blocks direct UDP).

## 7. Operations

- Update: `git pull` (or upload the new files), then `docker compose up -d --build`.
- Logs: `docker compose logs -f signaling caddy coturn`.
- Restart: `docker compose restart`.
- Backups: only `.env` and the Caddy volumes matter; no database is used.
- Security: use a long random TURN password, restrict SSH, keep the host patched, and never expose port 8080 directly to the internet (Caddy terminates TLS and proxies to it).

## 8. Optional TURN over TLS (port 5349)

Some corporate firewalls only allow TLS on port 443/5349. The default compose file uses TURN over UDP/TCP 3478, which works for most networks. For TURN over TLS, obtain a PEM certificate for `desk.example.com` (for example with `certbot certonly --standalone`), mount the certificate and key into the coturn container, remove `no-tls`/`no-dtls`, add `cert=/etc/letsencrypt/live/desk.example.com/fullchain.pem` and `pkey=/etc/letsencrypt/live/desk.example.com/privkey.pem`, publish port `5349`, and add `turns:desk.example.com:5349?transport=tcp` to `TurnUrls`.
