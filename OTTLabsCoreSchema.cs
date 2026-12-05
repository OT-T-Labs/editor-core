using Newtonsoft.Json.Linq;

namespace OTTLabs.Editor.MCP
{
    /// <summary>
    /// The declaration helpers of endpoint modules: a tool (T) with its input schema built from typed properties, and
    /// its annotation object. The MCP server builds its own catalogue with the same helpers.
    /// </summary>
    internal static class OTTLabsMCPSchema
    {
        internal static JObject T(string name, string path, string desc, JObject schema) =>
            new JObject { ["name"] = name, ["path"] = path, ["description"] = desc, ["inputSchema"] = schema };

        internal static JObject Schema(string[] required = null, JObject props = null)
        {
            var o = new JObject { ["type"] = "object" };
            if (props != null && props.Count > 0) o["properties"] = props;
            if (required != null && required.Length > 0) o["required"] = new JArray(required);
            return o;
        }

        internal static JObject Str(string desc, string[] values = null)
        {
            var o = new JObject { ["type"] = "string", ["description"] = desc };
            if (values != null) o["enum"] = new JArray(values);
            return o;
        }

        internal static JObject Int(string desc) => new JObject { ["type"] = "integer", ["description"] = desc };
        internal static JObject Num(string desc) => new JObject { ["type"] = "number", ["description"] = desc };
        internal static JObject Bool(string desc) => new JObject { ["type"] = "boolean", ["description"] = desc };
        internal static JObject Any(string desc) => new JObject { ["description"] = desc };

        internal static JObject Vec3(string desc) => new JObject
        {
            ["type"] = "array",
            ["items"] = new JObject { ["type"] = "number" },
            ["minItems"] = 3, ["maxItems"] = 3,
            ["description"] = desc
        };

        internal static JObject Vec2(string desc) => new JObject
        {
            ["type"] = "array",
            ["items"] = new JObject { ["type"] = "number" },
            ["minItems"] = 2, ["maxItems"] = 2,
            ["description"] = desc
        };

        internal static JObject ArrAny(string desc) => new JObject
        {
            ["type"] = "array",
            ["description"] = desc
        };

        /// <summary>An array of strings (hierarchy or asset paths, names, globs).</summary>
        internal static JObject StrArr(string desc) => ArrOf("string", desc);

        /// <summary>An array whose items all have one JSON type (object, array, number ...).</summary>
        internal static JObject ArrOf(string itemType, string desc) => new JObject
        {
            ["type"] = "array",
            ["items"] = new JObject { ["type"] = itemType },
            ["description"] = desc
        };

        /// <summary>The property set without the keys a handler does not honour for one endpoint.</summary>
        internal static JObject Without(JObject props, params string[] keys)
        {
            foreach (var k in keys) props.Remove(k);
            return props;
        }

        internal static JObject Obj(string desc) => new JObject { ["type"] = "object", ["description"] = desc };

        /// <summary>A pixel rect the handler parses from [x, y, w, h], {x, y, width, height} or "x,y,w,h".</summary>
        internal static JObject Rect(string desc) =>
            new JObject { ["type"] = new JArray("array", "object", "string"), ["description"] = desc };

        /// <summary>A parameter with the JSON types its handler accepts (instead of Any's every type).</summary>
        internal static JObject Typed(string desc, params string[] types) =>
            new JObject { ["type"] = types.Length == 1 ? (JToken)types[0] : new JArray(types), ["description"] = desc };

        /// <summary>
        /// The annotation object of a module endpoint: the title plus the hints that differ from the MCP spec defaults
        /// (readOnly false, destructive true, idempotent false, openWorld true).
        /// </summary>
        internal static JObject Annotations(string title, bool readOnly, bool destructive, bool idempotent, bool openWorld)
        {
            var a = new JObject();
            if (!string.IsNullOrEmpty(title)) a["title"] = title;
            if (readOnly)     a["readOnlyHint"]    = true;
            if (!destructive) a["destructiveHint"] = false;
            if (idempotent)   a["idempotentHint"]  = true;
            if (!openWorld)   a["openWorldHint"]   = false;
            return a;
        }
    }
}
