# NerdGram Diagram Conventions

## Mermaid Source

- A diagram is Mermaid source in a `.mmd` file. A flowchart is the usual type.
- YAML front matter, when present, is between `---` lines at the top.
- NerdGram settings are under the `nerdgram:` key in the front matter.
- Lint with `nerdgram_lint` before a save. Do not save a diagram that does
  not parse.

## Generated Diagrams

A diagram made from data has a generated block:

```text
%% nerdgram:generated
...
%% nerdgram:generated end
```

`nerdgram_upsert` and `nerdgram_refresh` replace only that block. Put hand
notes, extra nodes, and styles outside the block. The data file sits next to
the diagram, for example `Core.mmd` and `Core.lldp`. `nerdgram.source` in the
front matter records it.

## Linked Diagrams

A node opens another diagram with a Mermaid `click` line:

```mermaid
flowchart LR
  Core[Core] --> Atlanta[Atlanta]
  click Atlanta "Sites/Atlanta.mmd" "Open Atlanta"
```

- The path is relative to the folder of the current diagram.
- In `WAN.mmd`, `Sites/Atlanta.mmd` opens the site diagram.
- In `Sites/Atlanta.mmd`, `../WAN.mmd` opens the overview.
- The last quoted string is an optional tooltip.
- Only a `.mmd` path inside the library is a diagram link. NerdGram does not
  open an absolute path, `http`, `https`, `javascript:`, `data:`, or `file:`.
- In network JSON, a device `diagram` field becomes a `click` line.

To link a WAN overview to site diagrams:

1. Make each site diagram, for example `Sites/Atlanta.mmd`.
2. Add a `click` line to each site node in the overview.
3. Lint the overview. A missing target is a warning.

## Layers

Layers let the user dim all but one view: L1, L2, L3, a VLAN, a VRF, a
site, or a free tag. The diagram turns layers on with `layers: true` under
`nerdgram:` in the front matter. Tags are comment lines in the body:

```text
%% nerdgram:tag core-rtr l1 l3 site:atl
%% nerdgram:tag core-rtr>dist-sw#0 l1 l2 vlan:10,20,30-40
%% nerdgram:tag core-rtr>dist-sw#1 l3 vrf:GUEST
```

- The ref is a node id, or a link as `source>target`.
- `#n` is the 0-based order of that link pair in the source. No `#n` means
  `#0`.
- Reserved tags: `l1`, `l2`, `l3`, `vlan:<ids and ranges>`, `vrf:<name>`,
  `site:<name>`. Any other token is a free tag.
- A ref that matches nothing is ignored. The diagram still renders.
- `view: layered` on `network` data writes the tags for you.

### Remove a Link or a Layer

- To remove a link, delete its Mermaid edge line. Delete its tag lines too.
- To remove a `click` link, delete the `click` line.
- To clear one layer, delete that tag from the tag lines. A tag line with no
  tags left can go.
- Lint the source before `nerdgram_put`.
