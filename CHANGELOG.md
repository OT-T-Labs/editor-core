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
- Mesh simplification no longer uses up parts made of small faces first: where the faces around a collapse are smaller
  than the mesh's usual, its cost counts the usual area, so a thin ring (a glasses frame), a wire or a whisker is weighed
  by how far it would move. Before, such parts lost most of their triangles while the body kept its own, and a glasses
  frame broke into pieces.
- Mesh simplification can judge its damage where a renderer shows the mesh (`Settings.shown`, from
  `MeshDecimateTools.Shown`): the bones in their pose and the blendshapes at their weights, hide shapes at 0. The kept
  vertices keep their own data. A part modelled at another scale than it is shown (an eyeball as a unit sphere that
  its bind pose shrinks) or a morph that is always on (a smaller head, other ears) used to make the simplifier measure
  a shape nobody sees. `mesh/decimate` does so for the renderer at `path`. `MeshBuffer.Shape.AddOffset` adds a shape
  at a weight, between its frames as Unity blends them.
