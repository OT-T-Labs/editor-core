using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using Debug = UnityEngine.Debug;

namespace OTTLabs.Editor.MCP
{
    // ==========================================================================
    // Shared vocabulary
    // ==========================================================================

    /// <summary>The "reason" key of an error envelope: why a request did not produce its result.</summary>
    internal static class McpReason
    {
        public const string Busy              = "busy";                 // the main thread is occupied (a bake, a modal dialog, a long call)
        public const string Reloading         = "reloading";            // a domain reload is running or dropped the request
        public const string TimeoutNotStarted = "timeout_not_started";  // the wait ended before the handler started: nothing ran, safe to retry
        public const string TimeoutRunning    = "timeout_running";      // the handler started and had not finished: it may still complete
        public const string WaitElapsed       = "wait_elapsed";         // a requested wait ended before its condition held
        public const string Cancelled         = "cancelled";            // the caller or the user stopped it
        public const string Lost              = "lost";                 // its state did not survive a domain reload or an editor restart
        public const string Policy            = "policy";               // refused by a setting, a tool profile or the sandbox
        public const string WrongEditor       = "wrong_editor";         // the request names another project than this editor's
        public const string InvalidParams     = "invalid_params";       // arguments missing or malformed
        public const string NotFound          = "not_found";            // the named object, asset, run or entry does not exist
        public const string Unauthorized      = "unauthorized";         // missing or wrong bearer token
        public const string Internal          = "internal";             // a fault of the server itself
    }

    /// <summary>The way a request reached its handler (<see cref="McpRequestContext.Door"/>).</summary>
    internal static class McpDoor
    {
        public const string Rest     = "rest";       // an HTTP request to a REST path
        public const string Mcp      = "mcp";        // a JSON-RPC request on /mcp (the stdio bridge included)
        public const string Code     = "code";       // a tool call of a code/run script (code/call)
        public const string Pipeline = "pipeline";   // a pipeline step
        public const string Job      = "job";        // a jobs/start job
        public const string Batch    = "batch";      // one operation of a batch call
        public const string Internal = "internal";   // the server calling its own endpoints
    }

    // ==========================================================================
    // Envelopes
    // ==========================================================================

    /// <summary>
    /// The REST envelope, built through Json.NET so any message or payload is valid JSON:
    /// {"success":true,"result":...} or {"success":false,"error":"...","reason":"...","retryable":true}, plus the
    /// keys of <c>extra</c> (never replacing one of the above). "success" stays the first key: the decorators and
    /// the MCP layer test the envelope by its prefix. <see cref="MCPJson"/> builds the plain form, without extra keys.
    /// </summary>
    internal static class MCPEnvelope
    {
        public static string Ok(JToken result, JObject extra = null)
        {
            var envelope = new JObject
            {
                ["success"] = true,
                ["result"]  = result ?? JValue.CreateNull(),
            };
            Merge(envelope, extra);
            return envelope.ToString(Formatting.None);
        }

        /// <summary>An error envelope. <paramref name="reason"/> is one of <see cref="McpReason"/>.</summary>
        public static string Error(string message, string reason = null, bool? retryable = null, JObject extra = null)
        {
            var envelope = new JObject
            {
                ["success"] = false,
                ["error"]   = message ?? "",
            };
            if (!string.IsNullOrEmpty(reason)) envelope["reason"] = reason;
            if (retryable.HasValue) envelope["retryable"] = retryable.Value;
            Merge(envelope, extra);
            return envelope.ToString(Formatting.None);
        }

        private static void Merge(JObject envelope, JObject extra)
        {
            if (extra == null) return;
            foreach (var property in extra.Properties())
                if (envelope[property.Name] == null) envelope[property.Name] = property.Value.DeepClone();
        }
    }

    /// <summary>
    /// The handlers' REST envelope helpers. Ok(string) wraps a JSON text the caller built with Json.NET (a JObject's
    /// ToString or a constant); Ok(JToken) and Error escape every name, path and message through Json.NET, so a
    /// control character or a quote in a value always yields valid JSON (RFC 8259).
    /// </summary>
    public static class MCPJson
    {
        public static string Ok(string dataJson) =>
            "{\"success\":true,\"result\":" + (string.IsNullOrEmpty(dataJson) ? "null" : dataJson) + "}";

        public static string Ok(JToken data) => MCPEnvelope.Ok(data);

        public static string Error(string message) =>
            "{\"success\":false,\"error\":" + JsonConvert.ToString(message ?? "") + "}";
    }

    /// <summary>
    /// Request bodies parsed verbatim: strings stay strings (Json.NET's default turns an ISO timestamp into a local
    /// DateTime, which reaches a handler culture-formatted and without its offset), and text after the value is an
    /// error, as with JToken.Parse.
    /// </summary>
    internal static class MCPJsonText
    {
        public static JToken ParseToken(string json)
        {
            using (var reader = new JsonTextReader(new StringReader(json ?? "")) { DateParseHandling = DateParseHandling.None })
            {
                var token = JToken.ReadFrom(reader);
                while (reader.Read())
                    if (reader.TokenType != JsonToken.Comment)
                        throw new JsonReaderException("Additional text after the JSON value");
                return token;
            }
        }

        /// <summary>A JSON object; any other value is an error naming what was sent.</summary>
        public static JObject ParseObject(string json)
        {
            var token = ParseToken(json);
            var o = token as JObject;
            if (o == null) throw new JsonReaderException("Expected a JSON object, got " + token.Type.ToString().ToLowerInvariant());
            return o;
        }

        /// <summary>A JSON array; any other value is an error naming what was sent.</summary>
        public static JArray ParseArray(string json)
        {
            var token = ParseToken(json);
            var a = token as JArray;
            if (a == null) throw new JsonReaderException("Expected a JSON array, got " + token.Type.ToString().ToLowerInvariant());
            return a;
        }
    }

    /// <summary>
    /// A REST answer that is not JSON, such as an HTML page served to a browser GET. The handler returns the marker
    /// envelope {"__raw":{"contentType":"...","body":"..."}}; the REST transport sends the body as is under that
    /// content type, and over MCP the body becomes a plain text content block.
    /// </summary>
    internal static class MCPRaw
    {
        public const string Key = "__raw";
        private const string Prefix = "{\"" + Key + "\":";

        public static string Html(string html) => Text("text/html; charset=utf-8", html);

        public static string Text(string contentType, string body)
        {
            return new JObject
            {
                [Key] = new JObject
                {
                    ["contentType"] = string.IsNullOrEmpty(contentType) ? "text/plain; charset=utf-8" : contentType,
                    ["body"]        = body ?? "",
                },
            }.ToString(Formatting.None);
        }

        /// <summary>True when <paramref name="envelope"/> is a marker envelope; text types get a UTF-8 charset.</summary>
        public static bool TryRead(string envelope, out string contentType, out string body)
        {
            contentType = null;
            body = null;
            if (envelope == null || !envelope.StartsWith(Prefix, StringComparison.Ordinal)) return false;
            try { return TryRead(MCPJsonText.ParseObject(envelope), out contentType, out body); }
            catch { return false; }
        }

        public static bool TryRead(JObject envelope, out string contentType, out string body)
        {
            contentType = null;
            body = null;
            var raw = envelope?[Key] as JObject;
            if (raw == null) return false;
            var type = raw["contentType"];
            contentType = type != null && type.Type == JTokenType.String && ((string)type).Length > 0
                ? (string)type
                : "text/plain";
            if (contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) &&
                contentType.IndexOf("charset=", StringComparison.OrdinalIgnoreCase) < 0)
                contentType += "; charset=utf-8";
            var text = raw["body"];
            body = text == null || text.Type == JTokenType.Null ? ""
                 : text.Type == JTokenType.String ? (string)text
                 : text.ToString(Formatting.None);
            return true;
        }
    }

    /// <summary>
    /// A guard's refusal with the confirm marker: the parameter and the value that confirm the call, and the question to
    /// put to a human. The tool windows ask it in a dialog, MCP clients that support elicitation get the question, REST
    /// callers read the marker and set the parameter themselves.
    /// </summary>
    internal static class OTTLabsMCPConfirm
    {
        internal static string Refuse(string message, string param, JToken value, string question) =>
            MCPEnvelope.Error(message, McpReason.Policy, false, new JObject
            {
                ["confirm"] = new JObject { ["param"] = param, ["value"] = value, ["question"] = question },
            });
    }

    // ==========================================================================
    // Request context
    // ==========================================================================

    /// <summary>
    /// The request a handler is serving, per thread: on the main thread the request whose handler runs right now,
    /// on a listener thread the off-thread request it is answering, null otherwise. Scopes nest (a batch, a
    /// code/call or a tools/call runs inner calls): an inner scope inherits RequestId, RunId and the client from the
    /// enclosing one unless it names its own, and Dispose restores the enclosing scope. Deferral callbacks
    /// (OTTLabsMCPDeferrals.Defer) run under the context of the handler that registered them.
    /// </summary>
    internal sealed class McpRequestContext
    {
        [ThreadStatic] private static McpRequestContext _current;

        private McpRequestContext(string door, string path, string requestId, string runId,
                                  string clientName, string clientVersion, McpRequestContext outer)
        {
            Door          = door;
            Path          = path;
            RequestId     = requestId;
            RunId         = runId;
            ClientName    = clientName;
            ClientVersion = clientVersion;
            Outer         = outer;
            StartedUtc    = DateTime.UtcNow;
        }

        /// <summary>One of <see cref="McpDoor"/>.</summary>
        public string Door { get; }

        /// <summary>The endpoint path, or the MCP method for protocol work that is not a tool call.</summary>
        public string Path { get; }

        /// <summary>The caller's request id (the JSON-RPC id over MCP), or null.</summary>
        public string RequestId { get; }

        /// <summary>The code run, pipeline run or job this call belongs to, or null.</summary>
        public string RunId { get; }

        public string ClientName { get; }

        public string ClientVersion { get; }

        public DateTime StartedUtc { get; }

        /// <summary>The enclosing scope, or null for the outermost one.</summary>
        public McpRequestContext Outer { get; }

        public static McpRequestContext Current => _current;

        public static IDisposable Enter(string door, string path, string requestId = null, string runId = null,
                                        string clientName = null, string clientVersion = null)
        {
            var outer = _current;
            _current = new McpRequestContext(door, path,
                requestId     ?? outer?.RequestId,
                runId         ?? outer?.RunId,
                clientName    ?? outer?.ClientName,
                clientVersion ?? outer?.ClientVersion,
                outer);
            return new Scope(outer);
        }

        /// <summary>Make a saved context current again (null clears it); Dispose restores the previous one.</summary>
        internal static IDisposable Resume(McpRequestContext context)
        {
            var previous = _current;
            _current = context;
            return new Scope(previous);
        }

        /// <summary>Wrap a callback so it runs under <paramref name="context"/>; null stays null.</summary>
        internal static Func<T> Bind<T>(McpRequestContext context, Func<T> work)
        {
            if (work == null || context == null) return work;
            return () => { using (Resume(context)) return work(); };
        }

        internal static Action Bind(McpRequestContext context, Action work)
        {
            if (work == null || context == null) return work;
            return () => { using (Resume(context)) work(); };
        }

        /// <summary>A JSON-RPC id as text: a string id as itself, a number as its digits, null for none.</summary>
        internal static string IdText(JToken id)
        {
            if (id == null || id.Type == JTokenType.Null) return null;
            return id.Type == JTokenType.String ? (string)id : id.ToString(Formatting.None);
        }

        public JObject ToJson()
        {
            return new JObject
            {
                ["door"]          = Door,
                ["path"]          = Path,
                ["requestId"]     = RequestId,
                ["runId"]         = RunId,
                ["clientName"]    = ClientName,
                ["clientVersion"] = ClientVersion,
                ["startedUtc"]    = StartedUtc.ToString("o"),
            };
        }

        private static string Text(JToken token) =>
            token != null && token.Type == JTokenType.String ? (string)token : null;

        private sealed class Scope : IDisposable
        {
            private readonly McpRequestContext _restore;
            private bool _done;

            public Scope(McpRequestContext restore) { _restore = restore; }

            public void Dispose()
            {
                if (_done) return;
                _done = true;
                _current = _restore;
            }
        }
    }

    // ==========================================================================
    // Endpoint modules
    // ==========================================================================

    /// <summary>
    /// A family of REST endpoints that plugs in without editing the registry, the annotation table or the dispatch
    /// chain: every non-abstract class that implements it, in this assembly or one that references it (the MCP
    /// server, the Avatar Optimizer), and has a public or internal
    /// parameterless constructor is created once per domain (<see cref="OTTLabsMCPModules"/>); nothing registers
    /// itself. The constructor may run on any thread and must not touch Unity APIs. Paths must be new: the core
    /// switch and the 1.14 dispatchers answer before the modules are asked, and a declaration whose name or path the
    /// catalogue already has is dropped.
    /// </summary>
    internal interface IMcpModule
    {
        /// <summary>
        /// Declarations in the registry's own format: OTTLabsMCPSchema.T(name, path, description,
        /// OTTLabsMCPSchema.Schema(...)). A declaration may carry an "outputSchema" (a promise, as in
        /// OTTLabsMCPToolAnnotations) or "_meta". Called whenever the catalogue is built, on any thread.
        /// </summary>
        IEnumerable<JObject> Tools();

        /// <summary>
        /// Endpoint path to its annotation object as <see cref="OTTLabsMCPSchema.Annotations"/> builds it: the
        /// title plus the hints that differ from the spec defaults. Read on any thread. A readOnlyHint of true is
        /// also what lets the endpoint answer GET.
        /// </summary>
        IReadOnlyDictionary<string, JObject> Annotations { get; }

        /// <summary>
        /// Main thread; the contract of the other TryHandle dispatchers: true when the path is this module's, with
        /// the envelope in <paramref name="result"/> (null when the handler deferred through OTTLabsMCPDeferrals.Defer).
        /// </summary>
        bool TryHandle(string path, JObject p, out string result);
    }

    /// <summary>
    /// Optional for an <see cref="IMcpModule"/>: what the callers of its endpoints need to know beforehand. Deferring
    /// endpoints answer on a later editor frame (a batch refuses them, the tool windows wait for them); scene writers
    /// change scene objects in edit mode (the MCP server warns when they run in play mode). Read on any thread.
    /// </summary>
    internal interface IMcpModuleRules
    {
        /// <summary>Endpoint path to the parameters under which a call answers through a deferral: in words, and as the test.</summary>
        IReadOnlyDictionary<string, (string when, Func<JObject, bool> defers)> Deferring { get; }

        /// <summary>The endpoints that change scene objects in edit mode.</summary>
        IEnumerable<string> SceneWriters { get; }
    }

    /// <summary>The discovered <see cref="IMcpModule"/>s and the hooks the registry, the annotations and the dispatcher call.</summary>
    internal static class OTTLabsMCPModules
    {
        private static readonly object _lock = new object();
        private static IMcpModule[] _all;
        private static bool _building;

        /// <summary>Every module, ordered by full type name, created on first use.</summary>
        public static IReadOnlyList<IMcpModule> All
        {
            get
            {
                var all = Volatile.Read(ref _all);
                if (all != null) return all;
                lock (_lock)
                {
                    if (_all != null) return _all;
                    if (_building) return Array.Empty<IMcpModule>();
                    _building = true;
                    try { Volatile.Write(ref _all, OTTLabsMCPDiscovery.Create<IMcpModule>()); }
                    finally { _building = false; }
                    return _all;
                }
            }
        }

        /// <summary>OTTLabsMCPSchema.BuildTools: append every module's declarations (fresh copies).</summary>
        internal static void AppendTools(List<JObject> catalogue)
        {
            var modules = All;
            if (modules.Count == 0) return;

            HashSet<string> names = null, paths = null;
            foreach (var module in modules)
            {
                List<JObject> declared;
                try
                {
                    var tools = module.Tools();
                    declared = tools == null ? null : tools.Where(t => t != null).Select(t => (JObject)t.DeepClone()).ToList();
                }
                catch (Exception ex)
                {
                    OTTLabsMCPDiscovery.LogOnce(module, "Tools", ex);
                    continue;
                }
                if (declared == null || declared.Count == 0) continue;

                if (names == null)
                {
                    names = new HashSet<string>(StringComparer.Ordinal);
                    paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var existing in catalogue)
                    {
                        names.Add((string)existing["name"] ?? "");
                        paths.Add((string)existing["path"] ?? "");
                    }
                }

                foreach (var tool in declared)
                {
                    var name = tool["name"] as JValue;
                    var path = tool["path"] as JValue;
                    var nameText = name != null && name.Type == JTokenType.String ? (string)name : null;
                    var pathText = path != null && path.Type == JTokenType.String ? (string)path : null;
                    if (string.IsNullOrEmpty(nameText) || string.IsNullOrEmpty(pathText) ||
                        names.Contains(nameText) || paths.Contains(pathText))
                    {
                        OTTLabsMCPDiscovery.LogOnce(module, "Tools(" + (nameText ?? pathText ?? "?") + ")",
                            new InvalidOperationException("declaration without a name or path, or one the catalogue already has"));
                        continue;
                    }
                    names.Add(nameText);
                    paths.Add(pathText);
                    catalogue.Add(tool);
                }
            }
        }

        /// <summary>
        /// The hint block of a module endpoint in the format OTTLabsMCPToolAnnotations.For returns: a copy without
        /// the title and without hints at their spec default; null when nothing is left or no module knows the path.
        /// </summary>
        internal static JObject AnnotationsFor(string path)
        {
            var raw = Lookup(path);
            if (raw == null) return null;
            var hints = new JObject();
            foreach (var property in raw.Properties())
            {
                if (property.Name == "title" || IsDefaultHint(property.Name, property.Value)) continue;
                hints[property.Name] = property.Value.DeepClone();
            }
            return hints.Count > 0 ? hints : null;
        }

        /// <summary>The title a module gave an endpoint, or null.</summary>
        internal static string TitleFor(string path)
        {
            var title = Lookup(path)?["title"];
            return title != null && title.Type == JTokenType.String ? (string)title : null;
        }

        /// <summary>The MCP server after every built-in dispatcher, and the tool windows directly. Main thread.</summary>
        internal static bool TryHandle(string path, JObject p, out string result)
        {
            foreach (var module in All)
                if (module.TryHandle(path, p, out result)) return true;
            result = null;
            return false;
        }

        private static JObject Lookup(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            foreach (var module in All)
            {
                IReadOnlyDictionary<string, JObject> table;
                try { table = module.Annotations; }
                catch (Exception ex)
                {
                    OTTLabsMCPDiscovery.LogOnce(module, "Annotations", ex);
                    continue;
                }
                JObject found;
                if (table != null && table.TryGetValue(path, out found) && found != null) return found;
            }
            return null;
        }

        private static bool IsDefaultHint(string name, JToken value)
        {
            if (value == null || value.Type != JTokenType.Boolean) return false;
            bool set = (bool)value;
            switch (name)
            {
                case "readOnlyHint":    return !set;
                case "destructiveHint": return set;
                case "idempotentHint":  return !set;
                case "openWorldHint":   return set;
                default:                return false;
            }
        }
    

        /// <summary>The deferral rule a module gives <paramref name="path"/>; false when no module has one.</summary>
        internal static bool TryDeferRule(string path, out (string when, Func<JObject, bool> defers) rule)
        {
            rule = default;
            if (string.IsNullOrEmpty(path)) return false;
            foreach (var table in DeferTables())
                if (table.TryGetValue(path, out rule)) return true;
            return false;
        }

        /// <summary>Every module's deferral rules, the first module that names a path winning.</summary>
        internal static IEnumerable<KeyValuePair<string, (string when, Func<JObject, bool> defers)>> DeferRules()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var table in DeferTables())
                foreach (var kv in table)
                    if (seen.Add(kv.Key)) yield return kv;
        }

        /// <summary>True when a module declares <paramref name="path"/> a writer of scene objects.</summary>
        internal static bool IsSceneWriter(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            foreach (var writer in SceneWriterPaths())
                if (string.Equals(writer, path, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>Every scene writer the modules declare.</summary>
        internal static IEnumerable<string> SceneWriterPaths()
        {
            foreach (var module in All)
            {
                if (!(module is IMcpModuleRules rules)) continue;
                List<string> writers;
                try { writers = rules.SceneWriters?.Where(w => !string.IsNullOrEmpty(w)).ToList(); }
                catch (Exception ex)
                {
                    OTTLabsMCPDiscovery.LogOnce(module, "SceneWriters", ex);
                    continue;
                }
                if (writers == null) continue;
                foreach (var w in writers) yield return w;
            }
        }

        private static IEnumerable<IReadOnlyDictionary<string, (string when, Func<JObject, bool> defers)>> DeferTables()
        {
            foreach (var module in All)
            {
                if (!(module is IMcpModuleRules rules)) continue;
                IReadOnlyDictionary<string, (string when, Func<JObject, bool> defers)> table;
                try { table = rules.Deferring; }
                catch (Exception ex)
                {
                    OTTLabsMCPDiscovery.LogOnce(module, "Deferring", ex);
                    continue;
                }
                if (table != null) yield return table;
            }
        }
    }

    // ==========================================================================
    // Discovery
    // ==========================================================================

    /// <summary>Reflection discovery of the modules (and the MCP server's extensions), and their log-once error reporting.</summary>
    internal static class OTTLabsMCPDiscovery
    {
        private static readonly HashSet<string> _logged = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// One instance of every non-abstract class implementing <typeparamref name="T"/>, in the assembly that declares
        /// it or one that references that assembly, ordered by full type name.
        /// </summary>
        internal static T[] Create<T>() where T : class
        {
            var home = typeof(T).Assembly;
            var homeName = home.GetName().Name;
            var types = new List<Type>();
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly != home)
                {
                    bool references;
                    try { references = assembly.GetReferencedAssemblies().Any(r => r.Name == homeName); }
                    catch { continue; }
                    if (!references) continue;
                }
                try { types.AddRange(assembly.GetTypes()); }
                catch (ReflectionTypeLoadException ex) { types.AddRange(ex.Types.Where(t => t != null)); }
                catch { }
            }

            var found = new List<T>();
            foreach (var type in types.OrderBy(t => t.FullName, StringComparer.Ordinal))
            {
                if (type.IsAbstract || type.IsInterface || type.ContainsGenericParameters || !typeof(T).IsAssignableFrom(type))
                    continue;
                var ctor = type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                                               null, Type.EmptyTypes, null);
                if (ctor == null || !(ctor.IsPublic || ctor.IsAssembly || ctor.IsFamilyOrAssembly)) continue;
                try { found.Add((T)ctor.Invoke(null)); }
                catch (Exception ex)
                {
                    var inner = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                    Debug.LogWarning("[OTTLabsMCP] " + type.FullName + " could not be created and is skipped: " +
                                     inner.GetType().Name + ": " + inner.Message);
                }
            }
            return found.ToArray();
        }

        /// <summary>Warn once per type and member. Debug.Log is safe on any thread.</summary>
        internal static void LogOnce(object owner, string member, Exception ex)
        {
            var key = (owner != null ? owner.GetType().FullName : "?") + "." + member;
            lock (_logged)
            {
                if (!_logged.Add(key)) return;
            }
            Debug.LogWarning("[OTTLabsMCP] " + key + " failed and was skipped: " + ex.GetType().Name + ": " + ex.Message);
        }

        // Create them on the main thread at domain load, so a constructor normally runs there.
        [InitializeOnLoadMethod]
        private static void Prime()
        {
            _ = OTTLabsMCPModules.All;
        }
    }
}
