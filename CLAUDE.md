# OTT Labs Editor Core: working on the package

This repository is the Unity Editor package `de.ott-labs.editor-core`: the foundation the OTT Labs Avatar Optimizer
(`Y:\Git\avatar-optimizer`, `de.ott-labs.avatar-optimizer`), the OTT Labs World Tools (`Y:\Git\world-tools`,
`de.ott-labs.world-tools`) and the OTTLabs MCP Server (`Y:\Git\UnityMCP`, `de.ott-labs.ottlabs-mcp`) share. Using it is
in `README.md`.

## Rules

- C#: namespace `OTTLabs.Editor.MCP` (kept from the MCP server, where these types came from), types `internal`;
  `AssemblyInfo.cs` names the assemblies that may use them. Minimal comments, no commentary about fixed bugs, CRLF in
  the working copy.
- No en or em dashes anywhere; plain " - ". Commits say what the change does; no trailers.
- `main` is the release line: work on a branch, never push work in progress to `main`.
- Nothing here may reference the MCP server, the optimizer or the World Tools: the core compiles alone. No menu items
  of its own.
- A change of a shared type is a change of every package that builds on the core: compile them (below) before
  calling it done.

## Layout

| Area | Files |
|---|---|
| Contracts | `OTTLabsCoreContracts.cs`: `McpReason`, `McpDoor`, `MCPEnvelope`, `MCPJson`, `MCPJsonText`, `MCPRaw`, `OTTLabsMCPConfirm`, `McpRequestContext`, `IMcpModule`, `IMcpModuleRules`, `OTTLabsMCPModules`, `OTTLabsMCPDiscovery` |
| Deferrals | `OTTLabsCoreDeferral.cs`: `OTTLabsMCPDeferrals` (the pending slot, `Defer`, the ceiling), `DeferredOp` |
| Declarations | `OTTLabsCoreSchema.cs`: `OTTLabsMCPSchema` |
| Editor helpers | `OTTLabsCoreEditorUtil.cs`: `OTTLabsMCPSceneUtil`, `OTTLabsMCPEditorUtil`, `OTTLabsMCPLogTap`; `OTTLabsMCPValueConverter.cs` |
| Meshes | `OTTLabsMCPMeshBuffer.cs`, `OTTLabsMCPMeshDecimator.cs`, `OTTLabsMCPAvatarMeshes.cs`, `OTTLabsMCPMeshDecimate.cs` (the `mesh/decimate` module) |
| Tool windows | `OTTLabsMCPToolWindows.cs`: `McpToolClient`, `McpToolCall`, `McpToolUi`, `McpToolWindow`, `McpToolDialog` |
| VRCFury | `OTTLabsCoreVRCFury.cs`: `VRCFuryInterop` (serialized data only, no VRCFury reference, so stock VRCFury and forks alike) |

## Behaviour that the other packages rely on

- Modules are created once per domain from every assembly that references this one, ordered by full type name; a
  constructor must not touch Unity APIs. The MCP server appends their declarations after its own catalogue.
- A handler that waits calls `OTTLabsMCPDeferrals.Defer(...)` and returns null. Its caller clears the slot before the
  handler, sets `CeilingSeconds`, and takes the deferral right after (`TakePending`). The MCP server's queue, jobs,
  pipelines and tasks do this, and so does `McpToolClient`.
- `McpToolClient.Later` instead of `EditorApplication.delayCall` (that waits for an inspector update, which a
  background editor does not get). A modal dialog opens only in answer to a click.

## Build and test

- **Compile**: from the MCP repository, `python Tools~/run_checks.py --only compile --project <a project that compiled
  the three packages>` compiles the core alone, the optimizer against it, the MCP server against it. The sibling
  clones `../avatar-optimizer` and `../UnityMCP` are found by name (or set `OTTLABS_DEP_ROOTS`). The World Tools are
  not part of that check: they compile in the Unity project their work branch is checked out in.
- **The MCP checks** (`check_registry.py`, `check_docs.py`, the offline suites) read and compile this package with the
  server; run them after a change here too.
- **Into a project**: copy the tree to `<project>/Packages/de.ott-labs.editor-core/` (keep the installed `.meta` files);
  a new embedded package needs `UnityEditor.PackageManager.Client.Resolve()` before Unity compiles it.

## Releases

1. Bump `version` and `url` in `package.json`, `CHANGELOG.md` gets the release.
2. Commit on `main`, lightweight tag `vX.Y.Z`, push the tag. `.forgejo/workflows/release.yml` builds the ZIP, creates the
   release and uploads ZIP and `package.json` to the `ott-labs` bucket; the OTT-Labs listing picks it up within the hour.
3. Release order when a change spans packages: this core first, then the optimizer, then the MCP server, each
   depending on the version before it.
