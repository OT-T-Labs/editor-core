# Changelog

## 1.0.0 - unreleased

The shared editor foundation of the OT&T Labs tools, split out of the OTTLabs MCP Server 1.17.3 so that the Avatar
Optimizer works without the server and the server keeps every endpoint it had.

- From the MCP server, unchanged in name and behaviour: the result vocabulary (`McpReason`, `MCPEnvelope`, `MCPJson`,
  `MCPJsonText`, `MCPRaw`), `McpRequestContext` and `McpDoor`, `IMcpModule` with `OTTLabsMCPModules` and
  `OTTLabsMCPDiscovery`, the declaration helpers (now `OTTLabsMCPSchema`, with `Annotations` for the former
  `OTTLabsMCPToolAnnotations.Make`), the deferral (`OTTLabsMCPDeferrals`, `DeferredOp`), the confirm marker
  (`OTTLabsMCPConfirm.Refuse`), `MCPValueConverter`, `OTTLabsMCPSceneUtil`, the asset folder and type lookup helpers
  (`OTTLabsMCPEditorUtil`), `MeshBuffer`, the decimator, `OTTLabsMCPAvatarMeshes` and `mesh/decimate`.
- The tool window base (`McpToolClient`, `McpToolUi`, `McpToolWindow`, `McpToolDialog`): the client calls module
  endpoints directly and polls their deferrals itself (no MCP jobs), with a four-hour ceiling instead of a request
  timeout, a Cancel for every call that waits, and a progress fill read off "step k/n" lines. `McpToolUi.HostStatus`
  is a line a hosting package (the MCP server) shows in the window headers. The menu root is `OTT Labs/`.
- Modules are found in every assembly that references the core, not only in the one that declares the interface.
- New: `IMcpModuleRules` (which endpoints defer, which write scene objects) and `OTTLabsMCPLogTap`.
