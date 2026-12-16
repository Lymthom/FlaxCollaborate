# FlaxCollaborate (Team Create for Flax Engine 1.13.2)

A real-time, **Roblox Studio Team Create**–style collaborative editing plugin for **Flax Engine 1.13.2** (.NET 10 / C# 14).

## Features

- **Host-as-Editor Authority over Framed TCP:** Length-prefixed async TCP framing with optional session password, unique usernames, heartbeat/timeout detection, and Host **Kick** support.
- **Live Scene Synchronization:**
  - Automatic full snapshot of all loaded scenes on join (with unsaved-changes warning for the joining client) and on-demand **Resync from Host**.
  - Real-time Scene Graph sync: actor spawn, delete, duplicate, rename, reparent, reorder, active toggle, inspector property edits, attached scripts, and prefab links.
  - Smooth ~30 Hz gizmo transform streaming.
- **Soft Selection & Active Gizmo Edit Lock:**
  - Anyone can select and inspect any actor with per-user colored selection outlines.
  - Active gizmo dragging acquires an authoritative host lock on the actor(s) so two users cannot drag the same object simultaneously, displaying a `"Locked: <User>"` viewport badge.
- **Per-User Local Undo/Redo:** Remote edits bypass your local `Editor.Undo` stack; `Ctrl+Z` / `Ctrl+Y` undoes/redoes only your own edits and broadcasts the resulting state/hierarchy diff.
- **Collaborative `.cs` Script Editing (Drafts & Commit):**
  - Tracks local `Source/` `.cs` edits via file watcher + SHA-256 hashing.
  - Shows who is editing which script, detects conflicts, and pushes committed changes to all peers + triggers Flax hot-reload (with automatic session reconnect across script reloads).
- **Viewport Presence & Dockable Team Create UI:**
  - Interpolated colored 3D camera avatars, floating username pills, **Teleport to User**, and **Follow User** camera modes.
  - Dockable **Team Create** window (`Window -> Team Create (Collaborate)` or via the Status Bar indicator) with **Session**, **Collaborators**, **Drafts**, and **Chat & Activity** tabs.
- **Play Mode Support:** Entering Play Mode marks your status as `Playing` and queues incoming scene edits until you return to Edit Mode.
- **Drift Detection, Missing-Asset Warnings & Auto-Reconnect:** Periodic scene checksums verify all editors stay in sync (with a Status Bar `Drift!` alert + one-click **Resync**), missing local `.flax` asset references prompt you to `git pull`, and unexpected network drops automatically reconnect with exponential backoff.

## Requirements

- **Flax Engine 1.13.2** (or compatible 1.13.x build)
- **.NET 10 SDK**

## Usage

### Option A: Open Standalone (Testing / Demo)
Open `FlaxCollaborate.flaxproj` directly in Flax Editor 1.13.2. Two local Flax Editor instances on the same machine can connect via `127.0.0.1:25874` (Host in one, Join in the other).

### Option B: Headless Linux Dedicated Server (Recommended for Teams)
Run the standalone `.NET 10` server ([Server/FlaxCollaborate.Server](file:///c:/Users/Ole/Documents/repo/FlaxCollaborate/Server/FlaxCollaborate.Server/README.md)) on your Linux server (via `dotnet`, self-contained `linux-x64` binary, `systemd`, or `Docker`).

**How syncing & manual Git pushes work together:**
1. **First editor connects:** Seeds the empty server room with your current scene(s) and `Source/**/*.cs` files.
2. **Live edits:** Scene edits and `.cs` script commits are synced across all connected editors and persisted on the server (`snapshot/` + `journal.bin` + `scripts/`).
3. **Saving for Git:** Click **Save Local (Git)** in the **Session** tab (or `Ctrl+S` in Flax Editor) to write the synced `.scene` files to your local disk (committed `.cs` scripts are already written to `Source/`), then run `git commit && git push` as usual.
4. **Resetting from Git:** Click **Reset Server** in the **Session** tab to replace the server's stored state with your local Git checkout.

### Option C: Use as a Plugin in Your Own Project
1. Copy or submodule this repository into `<YourProject>/Plugins/FlaxCollaborate/`.
2. Add a reference to `<YourProject>/<YourProject>.flaxproj`:
   ```json
   "References": [
     { "Name": "$(EnginePath)/Flax.flaxproj" },
     { "Name": "$(ProjectPath)/Plugins/FlaxCollaborate/FlaxCollaborate.flaxproj" }
   ]
   ```
3. Re-open your project in Flax Editor 1.13.2 and open **Window -> Team Create (Collaborate)**.

## Building & Running Tests

Build the Editor plugin target with `Flax.Build.exe`:
```powershell
& 'C:\Program Files (x86)\Flax\Flax_1.13\Binaries\Tools\Flax.Build.exe' -log -workspace='.' -build -buildtargets=FlaxCollaborateEditorTarget -platform=Windows -arch=x64 -configuration=Development
```

Run the automated `.NET 10` protocol & loopback networking tests:
```powershell
dotnet run --project .\Tests\FlaxCollaborate.Tests\FlaxCollaborate.Tests.csproj
```
