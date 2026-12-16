# FlaxCollaborate Dedicated Server (Linux)

Headless, persistent collaboration server for **FlaxCollaborate** (Flax Engine 1.13.2 Team Create). It runs without Flax Engine on Linux and coordinates live scene synchronization, gizmo edit locks, script drafts/commits, viewport presence, and persistent session checkpoints.

---

## Configuration

Copy [`server.config.example.json`](./server.config.example.json) to `server.config.json` and adjust as needed:

```json
{
  "BindAddress": "0.0.0.0",
  "Port": 25874,
  "Password": "",
  "DataDir": "./data",
  "CheckpointIntervalSeconds": 60,
  "CheckpointDeltaThreshold": 50,
  "HeartbeatIntervalMs": 5000,
  "HeartbeatTimeoutMs": 15000
}
```

| Setting | Default | Description |
| --- | --- | --- |
| `BindAddress` | `0.0.0.0` | IP address to listen on (`0.0.0.0` for all interfaces). |
| `Port` | `25874` | TCP port for client connections. |
| `Password` | `""` | Optional shared session password (empty = no password). |
| `DataDir` | `./data` | Directory where session snapshots and delta logs are persisted. |
| `CheckpointIntervalSeconds` | `60` | Seconds between periodic state checkpoints. |
| `CheckpointDeltaThreshold` | `50` | Number of deltas before triggering an automatic checkpoint. |
| `HeartbeatIntervalMs` | `5000` | Server-to-client heartbeat interval in milliseconds. |
| `HeartbeatTimeoutMs` | `15000` | Disconnect timeout if no heartbeat/activity is received. |

---

## CLI Flags

Command-line flags override values from the config file (supports `--flag value` or `--flag=value`):

- `-h`, `--help` — Print usage information and exit.
- `--config <path>` — Path to the JSON configuration file (defaults to `server.config.json` in the working directory or application directory if present).
- `--bind <ip>` — Bind address (overrides `BindAddress`).
- `--port <port>` — Listening TCP port (overrides `Port`).
- `--password <secret>` — Session password (overrides `Password`).
- `--data-dir <path>` — Directory for persistent checkpoints and state (overrides `DataDir`).
- `--checkpoint-interval <seconds>` — Seconds between periodic checkpoints (overrides `CheckpointIntervalSeconds`).
- `--checkpoint-deltas <count>` — Delta count threshold for automatic checkpoints (overrides `CheckpointDeltaThreshold`).
- `--heartbeat-interval <ms>` — Heartbeat interval in milliseconds (overrides `HeartbeatIntervalMs`).
- `--heartbeat-timeout <ms>` — Heartbeat timeout in milliseconds (overrides `HeartbeatTimeoutMs`).

---

## Running on Linux

### Option 1: `dotnet run` (Development / Quick Test)

Requires the **.NET 10 SDK**. From the repository root:

```bash
dotnet run --project Server/FlaxCollaborate.Server/FlaxCollaborate.Server.csproj -- --config Server/FlaxCollaborate.Server/server.config.example.json --data-dir ./data
```

### Option 2: Self-Contained Binary + `systemd` (Production)

Publish a self-contained Linux x64 binary (no .NET runtime required on the target host) from the repository root:

```bash
dotnet publish Server/FlaxCollaborate.Server/FlaxCollaborate.Server.csproj \
  -c Release \
  -r linux-x64 \
  --self-contained true \
  -o ./publish/flaxcollaborate
```

Deploy to `/opt/flaxcollaborate` and install [`flaxcollaborate.service`](./flaxcollaborate.service):

```bash
# 1. Create dedicated system user and directories
sudo useradd --system --no-create-home --shell /usr/sbin/nologin flaxcollaborate
sudo mkdir -p /opt/flaxcollaborate /var/lib/flaxcollaborate

# 2. Copy published binaries and configuration
sudo cp -r ./publish/flaxcollaborate/* /opt/flaxcollaborate/
sudo cp Server/FlaxCollaborate.Server/server.config.example.json /opt/flaxcollaborate/server.config.json
sudo chown -R flaxcollaborate:flaxcollaborate /opt/flaxcollaborate /var/lib/flaxcollaborate
sudo chmod 600 /opt/flaxcollaborate/server.config.json

# 3. Install and start the systemd service
sudo cp Server/FlaxCollaborate.Server/flaxcollaborate.service /etc/systemd/system/flaxcollaborate.service
sudo systemctl daemon-reload
sudo systemctl enable --now flaxcollaborate
```

Check service status and logs:

```bash
sudo systemctl status flaxcollaborate
sudo journalctl -u flaxcollaborate -f
```

### Option 3: Docker & Portainer (Docker Compose)

A root [`docker-compose.yml`](../../docker-compose.yml) is included for one-click import into **Portainer** (Stacks → **Add stack** → **Repository**, pointing to `docker-compose.yml`):

- **Environment variables** you can set in Portainer:
  - `FLAX_COLLAB_PORT` (default `25874`)
  - `FLAX_COLLAB_PASSWORD` (default empty = open)
  - `FLAX_COLLAB_CHECKPOINT_INTERVAL` (default `60`)
  - `FLAX_COLLAB_CHECKPOINT_DELTAS` (default `50`)
  - `FLAX_COLLAB_HEARTBEAT_INTERVAL` (default `5000`)
  - `FLAX_COLLAB_HEARTBEAT_TIMEOUT` (default `15000`)
- Persists room state in the named volume `flaxcollaborate_data` mounted at `/data`.

Or build and run manually with Docker from the **repository root**:

```bash
docker compose up -d --build
```

To supply a custom `server.config.json`, mount it into the container and pass `--config`:

```bash
docker run -d \
  --name flaxcollaborate \
  --restart unless-stopped \
  -p 25874:25874/tcp \
  -v flaxcollaborate-data:/data \
  -v "$(pwd)/server.config.json:/app/server.config.json:ro" \
  flaxcollaborate-server --data-dir /data --config /app/server.config.json
```

---

## Firewall Configuration

Open TCP port **`25874`** on your server firewall:

- **UFW (Ubuntu / Debian):**
  ```bash
  sudo ufw allow 25874/tcp
  ```
- **firewalld (RHEL / Fedora / Rocky):**
  ```bash
  sudo firewall-cmd --permanent --add-port=25874/tcp
  sudo firewall-cmd --reload
  ```

If hosting behind a cloud provider or NAT, also allow inbound TCP `25874` in your security group / router port-forwarding rules.

---

## Admin Console Commands

When running interactively in a terminal (`dotnet run` or foreground binary), the server accepts admin commands on `stdin`:

| Command | Description |
| --- | --- |
| `help` | List available console commands. |
| `status` | Show server uptime, bind address/port, connected peer count, and checkpoint stats. |
| `peers` | List all currently connected collaborators. |
| `kick <username>` | Disconnect a connected collaborator by username. |
| `checkpoint` | Force an immediate state checkpoint to `DataDir`. |
| `quit` / `exit` | Flush a final checkpoint and gracefully shut down the server. |

---

## Team Workflow: Live Sync + `Save Local (Git)`

The dedicated server keeps the **live collaborative session** synchronized in real time across all connected Flax Editors (and persists checkpoints to `DataDir` so collaborators can disconnect and rejoin without losing work). Git remains the source of truth for project milestones:

1. **Collaborate Live:** Team members connect to the dedicated server from Flax Editor (`Window -> Team Create (Collaborate)`), editing scenes, actors, and `.cs` script drafts together in real time.
2. **Save Local (Git):** When a feature or milestone is ready to commit, a team member clicks **Save Local (Git)** in the Team Create window. This writes the synchronized scene state and committed scripts to their local Flax project working tree on disk.
3. **Commit & Push:** Review the local changes and push to your Git repository:
   ```bash
   git status
   git add -A
   git commit -m "Describe collaborative milestone"
   git push
   ```
