---
name: nerdgram
description: "Use the NerdGram MCP server to list, read, lint, render, create, and update Mermaid network diagrams. Load when the user mentions NerdGram or nerdgram1337, or asks to draw or update a topology diagram from CDP, LLDP, routing, ARP/MAC, CSV, or JSON data."
metadata:
  author: NetworkNerd1337
  version: "1.0.0"
---

# NerdGram Diagrams

[NerdGram1337](https://github.com/NetworkNerd1337/nerdgram1337) is a local,
self-hosted app for network diagrams in Mermaid. Each diagram is a `.mmd` file
in one workspace folder. NerdGram serves an MCP server at `/mcp` on its app
port, normally `8787`. Netclaw connects to it as the MCP server `nerdgram`.

Use this skill when the user wants to:

- find, read, or explain a NerdGram diagram
- draw a topology from `show cdp neighbors detail`, LLDP, `show ip route`,
  ARP and MAC tables, CSV, JSON, or NerdGram network JSON
- update a diagram after the network changed
- link a WAN overview to site diagrams
- tag a diagram with L1, L2, L3, VLAN, VRF, or site layers
- render a diagram to SVG or PNG, or compare two revisions

## Before You Start

1. Make sure that the server is connected. Use
   `search_tools(query: "all", server: "nerdgram")`.
2. If no tool comes back, the operator must add the server. Read
   `references/setup.md` and give the operator those steps.
3. Load each tool by its exact name before the first call, for example
   `load_tool(name: "nerdgram/nerdgram_list")`.

The token scope sets the tool list. A read token shows 8 tools. A read-write
token shows 21 tools. If a write tool is not in the list, the token is read
only. Tell the user that a read-write token is necessary for that change. Do
not try a different route to write the file.

## Security Rules

- The operator creates the NerdGram token on the NerdGram machine.
- Never ask the user to paste a token into the chat.
- Never write a token into a diagram, a memory, a file, or a reply.
- Recommend a read token when the user only wants to look at diagrams.
- Do not tell the user to put `/mcp` on the public internet. It is plain HTTP.

## Tool Summary

All tools have the `nerdgram_` prefix. The full parameter list is in
`references/tools.md`.

| Need | Tool |
| --- | --- |
| List a folder | `nerdgram_list` |
| Search names and text | `nerdgram_search` |
| Read one diagram and its hash | `nerdgram_get` |
| Read every diagram in a folder | `nerdgram_export` |
| Check Mermaid before a save | `nerdgram_lint` |
| Make SVG text or a PNG file | `nerdgram_render` |
| List or compare revisions | `nerdgram_history`, `nerdgram_diff` |
| Make a new diagram from Mermaid | `nerdgram_create` |
| Replace a diagram | `nerdgram_put` |
| Make a diagram from device data | `nerdgram_generate`, `nerdgram_upsert` |
| Update a diagram from new data | `nerdgram_refresh` |
| Organize files | `nerdgram_mkdir`, `nerdgram_rename`, `nerdgram_move`, `nerdgram_duplicate` |
| Find and replace in many diagrams | `nerdgram_replace_preview`, `nerdgram_replace_apply` |
| Name a revision | `nerdgram_baseline` |
| Move a diagram to the trash | `nerdgram_trash` |

## Procedure: Diagram From Device Data

1. Get the raw command output. The user can paste it, or another tool can
   collect it. NerdGram does not log in to devices.
2. Choose `format`: `cdp`, `lldp`, `route`, `arpmac`, `csv`, `json`, or
   `network`.
3. Put the raw text in `data`. Do not put a file path in `data`.
4. Call `nerdgram_upsert` with `path`, `data`, and `format`. Use
   `nerdgram_generate` only when the path must not exist.
5. Set `localDevice` when the paste has no device prompt.
6. Read the result. Then give the user the diagram path.

`nerdgram_upsert` writes only the block between `%% nerdgram:generated` and
`%% nerdgram:generated end`. Notes outside that block stay.

## Procedure: Edit Mermaid by Hand

1. Call `nerdgram_get`. Keep the content hash.
2. Change the Mermaid source. Do not add devices that the user or the data
   did not give you.
3. Call `nerdgram_lint` with `source`. Fix every error.
4. Call `nerdgram_put` with `expectedHash` set to the hash from step 1.
5. If the result is a conflict, the file changed. Read it again. Do not
   remove `expectedHash` to force the write.

Use `nerdgram_create` for a new file. It fails when the path exists.

## Procedure: Refresh After a Change

Call `nerdgram_refresh` with `path` and the new raw text in `data`. The
diagram keeps its format and view. A device that is not in the new data goes
off the diagram. Tell the user which devices went away.

## Linked Diagrams and Layers

A node opens another diagram with a Mermaid `click` line. NerdGram layers use
`%% nerdgram:tag` comment lines. Read `references/diagrams.md` before you add
links or tags.

## Pitfalls

- A path is a workspace path, such as `Sites/Atlanta.mmd`. A hidden path,
  `.meta`, or a path outside the workspace fails.
- `nerdgram_render` with `png` writes a file on the machine that runs the
  MCP server. It does not return image bytes. Render has a limit of 30 calls a
  minute for each token.
- `nerdgram_rename` and `nerdgram_move` update `click` links by default.
- `nerdgram_trash`, `nerdgram_put`, and `nerdgram_replace_apply` have the
  destructive hint. Ask the user before a trash or a bulk replace.
- Always call `nerdgram_replace_preview` before `nerdgram_replace_apply`.
- A diagram that is open in the NerdGram editor can block a save. Tell the
  user to close it, then try again.

## Verification

- Call `nerdgram_lint` with `path` after a save. Zero errors is the goal.
- Call `nerdgram_get` and make sure that the content has the change.
- `nerdgram_history` shows the new revision.
