# OTT Labs Editor Core

The editor foundation the OT&T Labs tools share. It has no window and no menu of its own: it is installed with the
packages that need it, the **OTT Labs Avatar Optimizer** and the **OTTLabs MCP Server**, and lets either work without
the other.

## What it provides

| Area | Types | What for |
|---|---|---|
| Endpoint modules | `IMcpModule`, `IMcpModuleRules`, `OTTLabsMCPModules`, `OTTLabsMCPDiscovery` | A family of endpoints (path, JSON body, JSON envelope) in any assembly that references the core. Found by reflection; the tool windows call them in the editor, the MCP server serves them to agents. |
| Declarations | `OTTLabsMCPSchema` (`T`, `Schema`, `Str`, `Int`, ... `Annotations`) | A module's tools with their input schema and annotations, in the format the MCP catalogue uses. |
| Answers | `MCPEnvelope`, `McpReason`, `MCPJson`, `MCPJsonText`, `MCPRaw`, `OTTLabsMCPConfirm` | The success and error envelopes, why a call failed, and a refusal that asks for confirmation. |
| Long work | `OTTLabsMCPDeferrals`, `DeferredOp`, `McpRequestContext`, `McpDoor` | A handler that answers on a later editor frame registers a deferral; the caller polls it. |
| Tool windows | `McpToolClient`, `McpToolCall`, `McpToolUi`, `McpToolWindow`, `McpToolDialog` | Calls of module endpoints from a window (confirmations as dialogs, progress, cancel) and the shared look of the OTT Labs windows. |
| Editor helpers | `OTTLabsMCPSceneUtil`, `OTTLabsMCPEditorUtil`, `MCPValueConverter`, `OTTLabsMCPLogTap` | Hierarchy paths, asset folders, type lookup by name, JSON to Unity values, the console lines a piece of work logs. |
| Meshes | `MeshBuffer`, `OTTLabsMCPMeshDecimator`, `OTTLabsMCPAvatarMeshes`, `mesh/decimate` | A mesh as plain arrays, edge-collapse simplification, reading and saving meshes. |
| VRCFury | `VRCFuryInterop` | VRCFury's components read and written through their serialized data, without a reference to VRCFury: what its Toggles turn on and off, the bones an Armature Link moves, the animations of Full Controllers and toggles and the objects their paths name when VRCFury builds. |

The types keep the names and the namespace (`OTTLabs.Editor.MCP`) they had in the MCP server, where they came from.
They are `internal`: the core shares them with `OttLabs.OTTLabsMCP.Editor`, `OttLabs.AvatarOptimizer.Editor` and
`OttLabs.WorldTools.Editor` only
(`AssemblyInfo.cs`). A new package that builds on it is added there.

## A module in a few lines

```csharp
internal sealed class MyModule : IMcpModule
{
    public IEnumerable<JObject> Tools()
    {
        yield return OTTLabsMCPSchema.T("my_hello", "my/hello", "Say hello.",
            OTTLabsMCPSchema.Schema(new[] { "name" }, new JObject { ["name"] = OTTLabsMCPSchema.Str("Who") }));
    }

    public IReadOnlyDictionary<string, JObject> Annotations { get; } = new Dictionary<string, JObject>
    {
        ["my/hello"] = OTTLabsMCPSchema.Annotations("Say Hello", readOnly: true, destructive: false, idempotent: true, openWorld: false),
    };

    public bool TryHandle(string path, JObject p, out string result)
    {
        result = path == "my/hello" ? MCPEnvelope.Ok("hello " + p["name"]) : null;
        return result != null;
    }
}
```

A window reaches it with `McpToolClient.CallNow("my/hello", body)` (quick) or `McpToolClient.Run(path, body, done)`
(one that defers); with the MCP server installed, agents see `my_hello` in `tools/list`.

## License

MIT, see `LICENSE`.
