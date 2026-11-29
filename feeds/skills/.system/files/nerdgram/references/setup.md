# NerdGram Setup

Give these steps to the operator. The operator runs them in a terminal. The
agent does not run them, because each step uses the token.

## 1. Install NerdGram

NerdGram runs in Docker or on Node.js 20 or later. The Docker image is
`ghcr.io/networknerd1337/nerdgram1337`. The full steps are in the
[NerdGram install guide](https://github.com/NetworkNerd1337/nerdgram1337/blob/main/docs/install.md).

```bash
docker run -d \
  --name nerdgram1337 \
  --restart unless-stopped \
  -p 127.0.0.1:8787:8787 \
  -e NERDGRAM_DATA_DIR=/data \
  -e NERDGRAM_INSTALL=docker \
  -v nerdgram-data:/data \
  ghcr.io/networknerd1337/nerdgram1337:latest
```

The npm package `nerdgram1337` installs the `nerdgram` command. That command
is a client for a NerdGram app that already runs. It includes the stdio MCP
proxy `nerdgram mcp`.

```bash
npm install -g nerdgram1337
```

## 2. Create a Token

Every `/mcp` call needs `Authorization: Bearer <token>`. Create the token on
the machine that runs NerdGram. NerdGram shows the token one time.

- Node.js: open `http://127.0.0.1:8787/settings#tokens`.
- Docker: run the command below. Settings cannot create a token in Docker.

```bash
docker exec nerdgram1337 nerdgram token create --name netclaw --scope read
```

Use `--scope read` when Netclaw only reads diagrams. A read token shows 8
tools. Use `--scope read-write` when Netclaw creates or changes diagrams. A
read-write token shows 21 tools.

## 3. Add the Server to Netclaw

HTTP keeps the token in the Netclaw secrets store. It does not go into
`netclaw.json`. Use this form when you can:

```bash
netclaw mcp add --transport http \
  --header "Authorization: Bearer <token>" \
  nerdgram http://127.0.0.1:8787/mcp
```

stdio uses the `nerdgram` command on the Netclaw host:

```bash
netclaw mcp add --transport stdio \
  --env NERDGRAM_URL=http://127.0.0.1:8787 \
  --env NERDGRAM_TOKEN=<token> \
  nerdgram -- nerdgram mcp
```

A Docker install on the same host can run the command in the container:

```bash
netclaw mcp add --transport stdio nerdgram -- docker exec -i \
  -e NERDGRAM_URL=http://127.0.0.1:8787 \
  -e NERDGRAM_TOKEN=<token> \
  nerdgram1337 nerdgram mcp
```

CAUTION: With `docker exec -e`, other local processes can see the token in
the process list. The HTTP form does not have this problem.

## 4. Check the Connection

```bash
netclaw mcp list
```

`connected` and a tool count show that the handshake worked. `netclaw status`
shows the same server as `mcp:nerdgram`.

Netclaw can warn that the server has tools that no audience has. The Personal
audience can use every tool, so that warning is expected for Personal.

## 5. Approvals

The approval key is `server/tool`. Use `netclaw mcp permissions` to set it.
This example asks before a trash or a bulk replace:

```json
{
  "Tools": {
    "AudienceProfiles": {
      "Personal": {
        "ApprovalPolicy": {
          "ToolOverrides": {
            "nerdgram/nerdgram_trash": "Approval",
            "nerdgram/nerdgram_replace_apply": "Approval"
          }
        }
      }
    }
  }
}
```

`nerdgram/nerdgram_put` also has the destructive hint. Add it when an
overwrite must ask first.

## 6. NerdGram on Another Machine

The default bind is loopback. For a Netclaw host on the LAN:

- Node.js: create the token first. Then start NerdGram with `HOST=0.0.0.0`.
- Docker: publish `<lan-ip>:8787:8787`. Set `NERDGRAM_ALLOWED_HOSTS` to the
  same address.
- Netclaw: use `http://<lan-ip>:8787/mcp` and the same Bearer header.

CAUTION: `/mcp` is plain HTTP. Keep it on a trusted network. Use a reverse
proxy for HTTPS.

The full guide is
[NerdGram MCP server](https://github.com/NetworkNerd1337/nerdgram1337/blob/main/docs/mcp.md).

## Errors

- **401**: the Bearer value is missing, unknown, or revoked. Create a new
  token on the NerdGram machine.
- **403 `Forbidden host`**: add the address to `NERDGRAM_ALLOWED_HOSTS`.
- **403 `Forbidden origin`**: the client sent an `Origin` that NerdGram does
  not accept. Netclaw sends no `Origin`.
- A write tool is missing: the token has read scope.

## MCP Prompt Skills

NerdGram also gives two MCP prompts. Netclaw shows them as the skills
`mcp__nerdgram__diagram_from_lldp` and `mcp__nerdgram__lint_and_fix`.
