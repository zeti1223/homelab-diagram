**English** | [Tiếng Việt](README.vi.md)

<div align="center">

# homelab-diagram

**Network diagrams for your homelab that know what a switch port, a VLAN and a Proxmox container are.**

Describe your lab (or let an AI do it), then fine-tune the diagram by drag and drop. Runs in your browser, your data stays with you.

<p>
  <img alt="Status: early preview" src="https://img.shields.io/badge/status-early%20preview-E8A33D?style=flat-square&labelColor=0f172a">
  <img alt=".NET 11" src="https://img.shields.io/badge/.NET-11-3b82f6?style=flat-square&logo=dotnet&labelColor=0f172a">
  <img alt="Windows, Linux, macOS" src="https://img.shields.io/badge/runs%20on-Windows%20%C2%B7%20Linux%20%C2%B7%20macOS-3b82f6?style=flat-square&labelColor=0f172a">
  <a href="LICENSE"><img alt="MIT license" src="https://img.shields.io/badge/license-MIT-3b82f6?style=flat-square&labelColor=0f172a"></a>
  <a href="https://github.com/Goblinmine/homelab-diagram/discussions"><img alt="Discussions" src="https://img.shields.io/github/discussions/Goblinmine/homelab-diagram?style=flat-square&labelColor=0f172a&color=3b82f6"></a>
  <a href="https://github.com/Goblinmine/homelab-diagram/stargazers"><img alt="GitHub stars" src="https://img.shields.io/github/stars/Goblinmine/homelab-diagram?style=flat-square&labelColor=0f172a&color=3b82f6"></a>
</p>

**[Try it online](https://goblinmine.github.io/homelab-diagram/)** · [Preview of the next version](https://goblinmine.github.io/homelab-diagram/next/) · [Get started](#get-started) · [Three ways to your diagram](#three-ways-to-your-diagram) · [Your data](#your-data-stays-with-you) · [Roadmap](#roadmap) · [Using the editor](docs/usage.md) · [Contributing](CONTRIBUTING.md)

<br>

<img src="docs/example.png" alt="A homelab diagram made with the editor: internet, ISP router, firewall, switch with VLAN ports, devices, and a Proxmox server with its VMs and containers" width="100%">

</div>

<br>

<h3 align="center">Three ways to your diagram</h3>

<table>
  <tr>
    <td align="center" width="33%">
      <b>By hand</b><br>
      <sub>Drag switches, routers, servers and VMs from the palette, connect ports, set networks and VLANs. Cables route themselves.</sub>
    </td>
    <td align="center" width="33%">
      <b>With an AI</b><br>
      <sub>An AI interviews you about your lab and writes the project file (<a href="CLAUDE.md"><code>CLAUDE.md</code></a> tells it how). Open the file and the editor arranges everything. Or <a href="#connect-an-ai-assistant-mcp">connect it over MCP</a> and watch it build the diagram in your tab.</sub>
    </td>
    <td align="center" width="33%">
      <b>From what you have</b><br>
      <sub><b>Open</b> reads an old <code>inventory.yaml</code> from the original script; <b>Import device list</b> takes a CSV or JSON from a scan, DHCP leases or a spreadsheet.</sub>
    </td>
  </tr>
</table>

<h3 align="center">Made for networks, not just boxes and arrows</h3>

<p align="center">
  Switches have real port rows with the networks of every port. Line width shows the link speed, trunks look different from access links,<br>
  and cards take the colour of their network. Any device holds hardware, VMs, containers, apps, storage pools and zones such as a DMZ.
</p>

<p align="center">
  <img src="docs/editor.png" alt="The editor: palette on the left, the diagram in the middle, a switch's port table on the right" width="100%">
</p>

<h3 align="center">Document the whole lab, not just the rack</h3>

<p align="center">
  Wi-Fi clients, WireGuard tunnels, Tailscale networks, UPS power, powerline adapters, LACP bonds, port forwards and backup jobs each have their own kind of line.<br>
  Clusters list their nodes; rooms, racks and sites hold what is drawn inside them. Every card keeps notes, links, tags, serials and warranty dates.<br>
  The <b>Inventory</b> view lists every device and app with its IP, network and location, grouped as you like, with a details pane for each; type in your devices there and the diagram arranges and cables them. It edits many at once, exports CSV or Markdown, and points out duplicate IPs and broken links.
</p>

<h3 align="center">Structure where it helps, freedom where you want it</h3>

<p align="center">
  Cards go wherever you drag them. VMs and containers flow into columns inside their device, so the 40th container doesn't mean tidying up the other 39.<br>
  Double-click to rename, right-click for actions, copy and paste, undo everything. Notes, areas and custom values cover what the built-in parts don't.
</p>

<p align="center">
  <img src="docs/img/editing.png" alt="Right-click menu on a card with rename, duplicate, copy, paste and delete" width="520">
</p>

<h3 align="center">Safe to share</h3>

<p align="center">
  Export a PNG or SVG with your real domain and Wi-Fi names replaced, ready for Reddit, a wiki or your docs.
</p>

<p align="center">
  <img src="docs/img/export.png" alt="Export dialog with format, resolution and the option to redact private details" width="400">
</p>

<br>

## Get started

**In your browser:** open **[goblinmine.github.io/homelab-diagram](https://goblinmine.github.io/homelab-diagram/)**, the latest release. Nothing to install; everything runs in your browser and your diagram is saved there. It needs Chrome or Edge 137, Firefox 131 or Safari 18.4 (iOS and iPadOS 18.4) or newer; an older browser shows what is missing instead of the editor.

**The preview of the next version:** [goblinmine.github.io/homelab-diagram/next](https://goblinmine.github.io/homelab-diagram/next/) is built from `main` after every change, so you can try what's coming. Things may break there. It keeps its diagrams apart from the release version and can open a copy of yours on its first start.

**On your own web server:** every [release](https://github.com/Goblinmine/homelab-diagram/releases) has the editor as a static site, `homelab-diagram-vX.Y.Z-web.zip`. Any web server can host it; the `README.txt` inside says how to serve it under a sub-path.

**With Docker:** on a NAS, a Pi or any Docker host, see [Self-host with Docker](#self-host-with-docker) below.

**On your computer:** download the zip for your system from the [latest release](https://github.com/Goblinmine/homelab-diagram/releases/latest), extract it and start the script in it. Nothing to install, no .NET needed.

| System | Zip | Start |
|---|---|---|
| Windows | `homelab-diagram-vX.Y.Z-win-x64.zip` | double-click `start.bat` |
| macOS, Apple silicon (M1 and later) | `…-osx-arm64.zip` | double-click `start.command` |
| macOS, Intel | `…-osx-x64.zip` | double-click `start.command` |
| Linux | `…-linux-x64.zip`, or `…-linux-arm64.zip` (Raspberry Pi OS 64-bit, ARM) | `./start.sh` in a terminal |

A small local server starts on `http://127.0.0.1:4780` and opens the editor in your browser. Click **Load example lab** to see how a finished diagram is built, **Start with a list of your devices** to type in your own lab, or start with an empty one. When you close the tab, the server stops by itself after about 10 seconds.

The app isn't signed with a certificate, so Windows and macOS ask once on the first start. **Windows** ("Windows protected your PC"): **More info** → **Run anyway**. **macOS** refuses `start.command` the first time: on macOS 15 and later click **Done**, then **System Settings → Privacy & Security → Open Anyway**; on older versions right-click `start.command` → **Open**. The `README.txt` in the zip has the details.

**From source,** with the [.NET 11 SDK](https://dotnet.microsoft.com/download):

```bash
git clone https://github.com/Goblinmine/homelab-diagram.git
cd homelab-diagram
dotnet run --project src/HomelabDiagram.Server
```

**Options** (after the start script, or after `--` with `dotnet run`): `--port 5000` uses a fixed port, `--no-browser` doesn't open the browser. `--hosted --port 8080` runs it as a server for your LAN: it listens on all addresses and keeps running when tabs close, and other devices open it as `http://<server>:8080`. Over plain `http://` the browser doesn't let the editor read the clipboard or show a save dialog; behind a reverse proxy with HTTPS it can (see [Self-host with Docker](#self-host-with-docker)).

How to work in the editor (adding devices, connecting ports, keyboard shortcuts) is in **[Using the editor](docs/usage.md)**. In the app, press <kbd>?</kbd> for the keyboard overview.

### Self-host with Docker

Releases after v0.3.0 also come as a Docker image for `linux/amd64` and `linux/arm64` (a Raspberry Pi with a 64-bit OS): `ghcr.io/goblinmine/homelab-diagram`. It serves the editor on port 8080:

```bash
docker run -d --name homelab-diagram -p 8080:8080 --restart unless-stopped ghcr.io/goblinmine/homelab-diagram:latest
```

Then open `http://<your-server>:8080`. With Docker Compose, in a `compose.yaml` (or your existing stack):

```yaml
services:
  homelab-diagram:
    image: ghcr.io/goblinmine/homelab-diagram:latest
    ports:
      - "8080:8080"   # another port on the host: "9000:8080"
    restart: unless-stopped
```

**Update:** `docker compose pull && docker compose up -d`, or `docker pull ghcr.io/goblinmine/homelab-diagram:latest` and create the container again. Instead of `latest` you can pin a version (`X.Y.Z`) or follow a minor version's fixes (`X.Y`).

**Your diagrams stay in each browser.** The server only hands out the editor: it stores nothing, has no accounts and needs no volume. Every visitor's diagrams are autosaved in their own browser and in the `.homelab.json` files they save, so back up those files, not the container. Each address has its own autosave: before you switch from `http://nas:8080` to `https://diagram.example.com`, save your diagram as a file and open it there. The container runs as a non-root user and also with `--read-only`.

**HTTPS and reverse proxies:** put it behind Caddy, Traefik, nginx or Nginx Proxy Manager like any web app, pointed at port 8080; nothing to configure in the container. Serve it at the root of a (sub)domain (`https://diagram.example.com/`); a sub-path (`https://example.com/diagram/`) doesn't work with the image yet, the static `-web.zip` above can do that. Plain `http://` from other devices works too, with two things the browser allows only over HTTPS (or on the server itself as `localhost`): **Open project from clipboard** can't read the clipboard (save the JSON as a file and open it), and Chrome and Edge download saved files instead of asking where to put them.

### Connect an AI assistant (MCP)

An AI assistant such as Claude Code can work on the diagram that is open in your editor tab, over MCP (Model Context Protocol). It asks about your lab and adds the networks, devices, VMs, cables and Wi-Fi links while you watch; you drag the cards into shape as it goes. It can also read the diagram, find cards, list its problems and look at a picture of it.

This needs the editor's own server: the download, Docker or `dotnet run`. The online version has no server, so it has no MCP.

**Claude Code:** start the editor, then run once:

```bash
claude mcp add --transport http homelab-diagram http://127.0.0.1:4780/mcp
```

Add `--scope user` to have it in every folder, not only the one you run it in. Then start Claude Code and say *"help me make a diagram of my homelab"*. **Connect an assistant** in the editor's status bar shows the command with your editor's address and a **Copy** button. When port 4780 is taken, the server uses another one and prints its MCP address when it starts; start it with a fixed port (`--port 4790`) if you want the address to stay the same.

**Claude Desktop** and other clients that start a program instead of connecting over HTTP: the server has a bridge mode for them. In `claude_desktop_config.json`:

```json
{
  "mcpServers": {
    "homelab-diagram": {
      "command": "/full/path/to/homelab-diagram/HomelabDiagram.Server",
      "args": ["--mcp-stdio", "--url", "http://127.0.0.1:4780/mcp"]
    }
  }
}
```

The command is the server in the folder you extracted (on Windows `HomelabDiagram.Server.exe`, with `\\` between folders); **Connect an assistant** shows this entry with the real path to copy. Claude Desktop opens the file under **Settings → Developer → Edit Config** (macOS `~/Library/Application Support/Claude/`, Windows `%APPDATA%\Claude\`, Linux `~/.config/Claude/`); keep the servers already listed there, then quit Claude Desktop completely and start it again. The bridge only passes the calls on: start the editor as usual and keep its tab open.

**You stay in control.** The first time the assistant uses the diagram, the tab asks **Allow an AI assistant?** After **Allow** the status bar shows **Assistant connected** with **Disconnect**; reloading or closing the tab ends it too. Every change the assistant makes is one undo step ("Assistant: add device nas"), with **Undo** in the status bar and <kbd>Ctrl</kbd>+<kbd>Z</kbd>. With no editor tab open, the assistant is told to ask you to open the editor; MCP doesn't keep the local server running, it still stops when you close the tab. More in [Using the editor](docs/usage.md#let-an-ai-assistant-edit-the-diagram).

**On a hosted server or Docker,** MCP is off unless you set a token of at least 16 characters (`openssl rand -hex 24` makes one) in `HOMELAB_MCP_TOKEN`:

```bash
docker run -d --name homelab-diagram -p 8080:8080 -e HOMELAB_MCP_TOKEN=paste-your-token-here --restart unless-stopped ghcr.io/goblinmine/homelab-diagram:latest
```

With Compose, put `HOMELAB_MCP_TOKEN: "<your token>"` under `environment:`. The log then says `MCP at /mcp with the token`. Clients send the token as a header: `claude mcp add --transport http homelab-diagram https://diagram.example.com/mcp --header "Authorization: Bearer <your token>"`; for Claude Desktop, `--url` is the server's address and `"env": { "HOMELAB_MCP_TOKEN": "<your token>" }` goes next to `args`. Each browser enters the token once in **Connect an assistant** before its tab takes calls. The token is the same for everyone who has it, so this is for a server you use alone or share with people you trust. Behind a reverse proxy, the tab talks to the server over a WebSocket: Caddy and Traefik pass it on, in Nginx Proxy Manager turn on **Websockets Support**.

## Shared diagram (viewer mode & secret-code editing on a hosted server)

On a hosted server or Docker, you can host a single shared diagram so anyone visiting the address sees it in read-only **viewer mode**, and only people with the secret code can unlock editing. It is off unless you set a secret code of at least 16 characters in `HOMELAB_EDIT_TOKEN` (or `HOMELAB_COLLAB_TOKEN`). The diagram is saved as `diagram.homelab.json` in `HOMELAB_DATA_DIR` (default `./data`):

```bash
docker run -d --name homelab-diagram -p 8080:8080 \
  -e HOMELAB_EDIT_TOKEN=paste-your-secret-code-here \
  -v homelab-data:/app/data \
  -e HOMELAB_DATA_DIR=/app/data \
  --restart unless-stopped ghcr.io/goblinmine/homelab-diagram:latest
```

Visitors see the diagram immediately without entering a token, and receive live updates over `/ws/collab`. Click **Unlock editing** in the toolbar (or **Viewer mode · Unlock** in the status bar) and enter the secret code to edit and save changes to the server. Behind a reverse proxy, enable WebSocket support for `/ws/collab`.

## Your data stays with you

- The editor runs in your browser, also on the online version. Your diagram is autosaved in the browser and in the `.homelab.json` files you save; it is not uploaded anywhere.
- The local version's server only serves the app on `127.0.0.1` (unless you start it with `--hosted`) and stops when you close the tab. The Docker image serves it to your network and keeps running; it stores nothing either, and diagrams stay in each visitor's browser.
- The only outside requests are service icons, fetched from the [dashboard-icons](https://github.com/homarr-labs/dashboard-icons) CDN when you pick them. They are then stored in your project file.
- Exports can hide your domain and Wi-Fi names (on by default).
- An AI assistant connected over MCP sees nothing until you click **Allow** in the editor tab. After that, what it reads (the diagram as it is, with real names and addresses) goes to that assistant's provider, as anything you type into its chat does. The editor itself sends it nowhere: the assistant's program talks to your server, which passes each call to your tab. The diagram stays in your browser and your files as before.

## Roadmap

- A light theme, a hosted version
- The Docker image under a sub-path (`https://example.com/diagram/`), set by an environment variable

Ideas and feedback are welcome in [Discussions](https://github.com/Goblinmine/homelab-diagram/discussions). The direction of the editor is discussed in [#8](https://github.com/Goblinmine/homelab-diagram/discussions/8), and the project's logo and name in [#10](https://github.com/Goblinmine/homelab-diagram/discussions/10). Issues are for bugs, with steps to reproduce.

The original Python script (`build.py` + `inventory.yaml`) is still available on the [`legacy`](https://github.com/Goblinmine/homelab-diagram/tree/legacy) branch.

<details>
<summary><b>Development</b></summary>
<br>

```bash
dotnet test                                        # all tests
dotnet run --project src/HomelabDiagram.Server -- --port 4799 --no-browser
scripts/publish.sh linux-x64                       # → dist/homelab-diagram-v<version>-linux-x64.zip
docker buildx build -t homelab-diagram .           # the Docker image (BuildKit), then: docker run -p 8080:8080 homelab-diagram
```

How the code is organised, the rules for changes, and how to add a translation: [CONTRIBUTING.md](CONTRIBUTING.md).

</details>

## Background

This started as the script behind the network diagram of my own homelab, which I posted on r/homelab. It was built together with Claude in Claude Code. After the post got a lot of interest, the script became this editor, so that other labs work without editing code.

## License

The code and the built-in icons are MIT licensed, see [LICENSE](LICENSE).

- Service icons come from [homarr-labs/dashboard-icons](https://github.com/homarr-labs/dashboard-icons) and are downloaded on demand. The logos belong to their projects.
- The fonts [Fira Sans and Fira Code](https://github.com/mozilla/Fira) are bundled under the SIL Open Font License (licences in `src/HomelabDiagram.App/wwwroot/fonts/`).
