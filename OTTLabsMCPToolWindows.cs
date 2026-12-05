using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace OTTLabs.Editor.MCP
{
    /// <summary>The states of a <see cref="McpToolCall"/>.</summary>
    internal static class McpToolCallStatus
    {
        public const string Queued    = "queued";
        public const string Running   = "running";
        public const string Done      = "done";
        public const string Failed    = "failed";
        public const string Cancelled = "cancelled";

        public static bool IsFinal(string status) => status == Done || status == Failed || status == Cancelled;
    }

    /// <summary>
    /// One call of an endpoint from an editor window: the path and body, and once it is answered the handler's
    /// envelope. A call that waits carries its progress line while it runs.
    /// </summary>
    internal sealed class McpToolCall
    {
        public readonly string Path;
        public JObject Body;
        public readonly Action<McpToolCall> Done;
        public readonly bool AskToConfirm;
        public string Status = McpToolCallStatus.Queued;
        public string Progress;
        public double? Fraction;
        public JObject Envelope;
        public double Started = EditorApplication.timeSinceStartup, Ended;
        internal DeferredOp Deferral;

        public McpToolCall(string path, JObject body, Action<McpToolCall> done, bool askToConfirm)
        {
            Path = path;
            Body = body ?? new JObject();
            Done = done;
            AskToConfirm = askToConfirm;
        }

        public bool Finished => McpToolCallStatus.IsFinal(Status);
        public bool Running => !Finished;
        public bool Cancellable => Running && Deferral != null;
        public bool Ok => Envelope?["success"]?.Type == JTokenType.Boolean && (bool)Envelope["success"];
        public JToken Result => Envelope?["result"];
        public JObject ResultObject => Envelope?["result"] as JObject;
        public string Error => Envelope?["error"]?.ToString();
        public JObject Confirm => Envelope?["confirm"] as JObject;
        public double Seconds => Math.Round((Finished ? Ended : EditorApplication.timeSinceStartup) - Started, 1);
    }

    /// <summary>
    /// Runs endpoints of the installed modules in this editor for the tool windows, without any server: the module's
    /// handler is called directly (door internal), and when it answers through a deferral the deferral is polled once
    /// per editor update until it is done. A refusal that asks for a confirming parameter becomes a dialog; on yes the
    /// call runs again with that parameter. Main thread only.
    /// </summary>
    internal static class McpToolClient
    {
        /// <summary>The longest a tool window waits for one call: the work itself decides, not a request timeout.</summary>
        public const float WaitCeilingSeconds = 4f * 3600f;

        private static readonly List<McpToolCall> _pending = new List<McpToolCall>();
        private static readonly Queue<Action> _later = new Queue<Action>();
        private static bool _hooked;
        private static double _nextPoll;

        /// <summary>Starts a call after the current GUI event, so no handler or dialog runs inside OnGUI.</summary>
        public static McpToolCall Run(string path, JObject body, Action<McpToolCall> done, bool askToConfirm = true)
        {
            var call = new McpToolCall(path, body, done, askToConfirm);
            Later(() => Dispatch(call));
            return call;
        }

        /// <summary>
        /// Runs an action on the next editor update. EditorApplication.delayCall waits for an inspector update, and
        /// those do not come while the editor is in the background; the update loop does.
        /// </summary>
        public static void Later(Action action)
        {
            _later.Enqueue(action);
            Hook();
        }

        /// <summary>Calls an endpoint that answers at once and returns its envelope.</summary>
        public static JObject CallNow(string path, JObject body)
        {
            string envelope = Invoke(path, body ?? new JObject(), out var deferral);
            if (deferral != null)
            {
                try { deferral.OnCancel?.Invoke(); } catch (Exception ex) { Debug.LogException(ex); }
                envelope = MCPEnvelope.Error(path + " waits: run it with McpToolClient.Run", McpReason.InvalidParams, false);
            }
            return Parse(envelope);
        }

        public static void Cancel(McpToolCall call)
        {
            if (call == null || call.Finished || call.Deferral == null) return;
            try { call.Deferral.OnCancel?.Invoke(); } catch (Exception ex) { Debug.LogException(ex); }
            Complete(call, MCPEnvelope.Error("cancelled", McpReason.Cancelled), McpToolCallStatus.Cancelled);
        }

        // The module handler under the internal door, with the window's wait ceiling for a deferral it registers.
        private static string Invoke(string path, JObject body, out DeferredOp deferral)
        {
            string envelope;
            float ceiling = OTTLabsMCPDeferrals.CeilingSeconds;
            OTTLabsMCPDeferrals.ClearPending();
            OTTLabsMCPDeferrals.CeilingSeconds = WaitCeilingSeconds;
            try
            {
                using (McpRequestContext.Enter(McpDoor.Internal, path))
                    envelope = OTTLabsMCPModules.TryHandle(path, body, out var answer)
                        ? answer
                        : MCPEnvelope.Error("No installed package answers " + path, McpReason.NotFound, false);
            }
            catch (Exception ex)
            {
                OTTLabsMCPDeferrals.CancelPending();
                deferral = null;
                return MCPEnvelope.Error(ex.Message, McpReason.Internal, false);
            }
            finally
            {
                OTTLabsMCPDeferrals.CeilingSeconds = ceiling;
            }
            deferral = OTTLabsMCPDeferrals.TakePending();
            return envelope;
        }

        private static void Dispatch(McpToolCall call)
        {
            call.Status = McpToolCallStatus.Running;
            call.Envelope = null;
            call.Progress = null;
            call.Fraction = null;
            call.Started = EditorApplication.timeSinceStartup;
            string envelope = Invoke(call.Path, (JObject)call.Body.DeepClone(), out var deferral);
            if (deferral != null)
            {
                call.Deferral = deferral;
                _pending.Add(call);
                Hook();
                RepaintWindows();
                return;
            }
            Complete(call, envelope, null);
        }

        private static void Hook()
        {
            if (_hooked) return;
            _hooked = true;
            EditorApplication.update += Pump;
        }

        private static void Pump()
        {
            while (_later.Count > 0)
            {
                var action = _later.Dequeue();
                try { action(); }
                catch (Exception ex) { Debug.LogException(ex); }
            }
            double now = EditorApplication.timeSinceStartup;
            if (now >= _nextPoll || _pending.Count == 0)
            {
                _nextPoll = now + 0.1;
                bool changed = false;
                foreach (var call in _pending.ToArray())
                    changed |= Advance(call);
                if (changed) RepaintWindows();
            }
            if (_pending.Count == 0 && _later.Count == 0 && _hooked)
            {
                _hooked = false;
                EditorApplication.update -= Pump;
            }
        }

        private static bool Advance(McpToolCall call)
        {
            var op = call.Deferral;
            try
            {
                string line = op.ProgressMessage?.Invoke();
                bool changed = line != call.Progress;
                call.Progress = line;
                call.Fraction = FractionOf(line);
                if (op.IsDone()) { Complete(call, op.BuildResult(), null); return true; }
                if (EditorApplication.timeSinceStartup >= op.Deadline)
                {
                    Complete(call, op.OnTimeout != null ? op.OnTimeout() : MCPEnvelope.Error("The wait ran out", McpReason.WaitElapsed), null);
                    return true;
                }
                return changed;
            }
            catch (Exception ex)
            {
                Complete(call, MCPEnvelope.Error(ex.Message, McpReason.Internal, false), McpToolCallStatus.Failed);
                return true;
            }
        }

        // "step 3/7" or "(3 of 7)" in a progress line gives the bar its fill; a line without one leaves it moving.
        private static double? FractionOf(string line)
        {
            if (string.IsNullOrEmpty(line)) return null;
            var m = System.Text.RegularExpressions.Regex.Match(line, @"(\d+)\s*(?:/|of)\s*(\d+)");
            if (!m.Success) return null;
            double done = double.Parse(m.Groups[1].Value), all = double.Parse(m.Groups[2].Value);
            return all > 0 ? Math.Max(0, Math.Min(1, (done - 1) / all)) : (double?)null;
        }

        private static void Complete(McpToolCall call, string envelope, string status)
        {
            _pending.Remove(call);
            call.Deferral = null;
            call.Envelope = Parse(envelope);
            call.Status = status ?? (call.Ok ? McpToolCallStatus.Done : McpToolCallStatus.Failed);
            call.Ended = EditorApplication.timeSinceStartup;

            var confirm = call.Confirm;
            if (call.AskToConfirm && !call.Ok && confirm?["param"] != null)
            {
                string question = confirm["question"]?.ToString() ?? "Continue?";
                if (EditorUtility.DisplayDialog("OTT Labs", question + "\n\n" + call.Error, "Continue", "Cancel"))
                {
                    call.Body[confirm["param"].ToString()] = confirm["value"]?.DeepClone() ?? true;
                    Dispatch(call);
                    return;
                }
            }
            try { call.Done?.Invoke(call); }
            catch (Exception ex) { Debug.LogException(ex); }
            RepaintWindows();
        }

        private static JObject Parse(string envelope)
        {
            if (string.IsNullOrEmpty(envelope)) return new JObject { ["success"] = false, ["error"] = "no answer" };
            try { return MCPJsonText.ParseToken(envelope) as JObject ?? new JObject { ["success"] = true, ["result"] = envelope }; }
            catch (Exception) { return new JObject { ["success"] = true, ["result"] = envelope }; }
        }

        internal static void RepaintWindows()
        {
            foreach (var w in Resources.FindObjectsOfTypeAll<EditorWindow>())
                if (w is McpToolWindow || w is McpToolDialog) w.Repaint();
        }
    }

    /// <summary>
    /// The look the OTT Labs tool windows share: a dark page of rounded cards (a light one on the light skin), an accent
    /// colour for primary actions and links, pill switches, VRChat rank colours, call progress and a JSON viewer.
    /// </summary>
    [InitializeOnLoad]
    internal static class McpToolUi
    {
        static McpToolUi()
        {
            AssemblyReloadEvents.beforeAssemblyReload += Release;
        }

        public static bool Dark => EditorGUIUtility.isProSkin;

        /// <summary>A status line a package that hosts the endpoints for other clients shows in the window headers (the MCP server sets it), or null.</summary>
        public static Func<string> HostStatus;

        public static Color Background => Dark ? Rgb(0x1A1A1A) : Rgb(0xBDBDBD);
        public static Color Card => Dark ? Rgb(0x323232) : Rgb(0xD9D9D9);
        public static Color CardAlt => Dark ? Rgb(0x2A2A2A) : Rgb(0xD0D0D0);
        public static Color Inset => Dark ? Rgb(0x1A1A1A) : Rgb(0xE8E8E8);
        public static Color Selected => Dark ? Rgb(0x2A323D) : Rgb(0xB7CCEA);
        public static Color Outline => Dark ? Rgb(0x3A3A3A) : Rgb(0xAAAAAA);
        public static Color Text => Dark ? Rgb(0xD2D2D2) : Rgb(0x1E1E1E);
        public static Color TextDim => Dark ? Rgb(0x8C8C8C) : Rgb(0x555555);
        public static Color Accent => Dark ? Rgb(0x81B4FF) : Rgb(0x2F6FD6);
        public static Color OnAccent => Dark ? Rgb(0x141414) : Color.white;
        public static Color Good => Dark ? Rgb(0x66BB6A) : Rgb(0x2E7D32);
        public static Color Bad => Dark ? Rgb(0xFF6B6B) : Rgb(0xC62828);
        public static Color Warn => Dark ? Rgb(0xFF9F43) : Rgb(0xB85600);
        private static Color SwitchOff => Dark ? Rgb(0x5A5A5A) : Rgb(0x9E9E9E);

        public static Color Rgb(int hex) => new Color(((hex >> 16) & 0xFF) / 255f, ((hex >> 8) & 0xFF) / 255f, (hex & 0xFF) / 255f, 1f);
        public static string Hex(Color c) => ColorUtility.ToHtmlStringRGB(c);
        public static string Colored(string text, Color c) => "<color=#" + Hex(c) + ">" + text + "</color>";

        // -- Textures ---------------------------------------------------------------------------------------

        private static readonly Dictionary<string, Texture2D> _textures = new Dictionary<string, Texture2D>();

        private static void Release()
        {
            foreach (var t in _textures.Values) if (t != null) UnityEngine.Object.DestroyImmediate(t);
            _textures.Clear();
            _styles.Clear();
        }

        /// <summary>A rounded rectangle with a one pixel outline, for nine-slice backgrounds.</summary>
        private static Texture2D Rounded(Color fill, Color outline, int radius)
        {
            string key = "r" + Hex(fill) + Hex(outline) + radius;
            if (_textures.TryGetValue(key, out var tex) && tex != null) return tex;
            int size = radius * 2 + 4;
            tex = NewTexture(size, size);
            var pixels = new Color[size * size];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float px = x + 0.5f, py = y + 0.5f;
                    float qx = px - Mathf.Clamp(px, radius, size - radius), qy = py - Mathf.Clamp(py, radius, size - radius);
                    float edge = radius - Mathf.Sqrt(qx * qx + qy * qy);
                    var c = Color.Lerp(outline, fill, Mathf.Clamp01(edge - 1f));
                    c.a *= Mathf.Clamp01(edge + 0.5f);
                    pixels[y * size + x] = c;
                }
            tex.SetPixels(pixels);
            tex.Apply();
            _textures[key] = tex;
            return tex;
        }

        /// <summary>A white capsule (or circle when square), drawn tinted at any size.</summary>
        private static Texture2D Capsule(int width, int height)
        {
            string key = "c" + width + "x" + height;
            if (_textures.TryGetValue(key, out var tex) && tex != null) return tex;
            tex = NewTexture(width, height);
            float r = height * 0.5f;
            var pixels = new Color[width * height];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    float px = x + 0.5f, py = y + 0.5f;
                    float cx = Mathf.Clamp(px, r, width - r);
                    float d = Mathf.Sqrt((px - cx) * (px - cx) + (py - r) * (py - r));
                    pixels[y * width + x] = new Color(1f, 1f, 1f, Mathf.Clamp01(r - d + 0.5f));
                }
            tex.SetPixels(pixels);
            tex.Apply();
            _textures[key] = tex;
            return tex;
        }

        private static Texture2D NewTexture(int w, int h) =>
            new Texture2D(w, h, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };

        // -- Styles -----------------------------------------------------------------------------------------

        private static readonly Dictionary<string, GUIStyle> _styles = new Dictionary<string, GUIStyle>();

        private static GUIStyle Style(string key, Func<GUIStyle> make)
        {
            string k = key + (Dark ? "d" : "l");
            if (_styles.TryGetValue(k, out var s) && s != null && (s.normal.background != null || !k.StartsWith("bg", StringComparison.Ordinal))) return s;
            s = make();
            _styles[k] = s;
            return s;
        }

        private static GUIStyle Box(string key, Color fill, RectOffset padding, RectOffset margin) => Style("bg" + key, () =>
        {
            var s = new GUIStyle { padding = padding, margin = margin, border = new RectOffset(6, 6, 6, 6) };
            s.normal.background = Rounded(fill, Dark ? Color.Lerp(fill, Color.white, 0.06f) : Color.Lerp(fill, Color.black, 0.12f), 4);
            return s;
        });

        public static GUIStyle CardStyle => Box("card", Card, new RectOffset(12, 12, 10, 12), new RectOffset(12, 12, 0, 10));
        public static GUIStyle StepStyle => Box("step", CardAlt, new RectOffset(10, 10, 8, 8), new RectOffset(12, 12, 0, 8));
        public static GUIStyle InsetStyle => Box("inset", Inset, new RectOffset(0, 0, 3, 3), new RectOffset(0, 0, 4, 4));
        public static GUIStyle PanelStyle => Box("panel", CardAlt, new RectOffset(12, 12, 8, 8), new RectOffset(0, 0, 4, 6));

        public static GUIStyle TitleText => Style("title", () => MakeText(EditorStyles.boldLabel, 13, Text, FontStyle.Bold));
        public static GUIStyle HeadText => Style("head", () => MakeText(EditorStyles.boldLabel, 12, Text, FontStyle.Bold));
        public static GUIStyle BodyText => Style("body", () => MakeText(EditorStyles.label, 0, Text, FontStyle.Normal));
        public static GUIStyle DimText => Style("dim", () => { var s = MakeText(EditorStyles.miniLabel, 11, TextDim, FontStyle.Normal); s.wordWrap = true; return s; });
        public static GUIStyle DimRight => Style("dimR", () => { var s = MakeText(EditorStyles.miniLabel, 11, TextDim, FontStyle.Normal); s.alignment = TextAnchor.MiddleRight; return s; });
        public static GUIStyle RichText => Style("rich", () => { var s = MakeText(EditorStyles.label, 0, Text, FontStyle.Normal); s.wordWrap = true; return s; });
        public static GUIStyle RichRight => Style("richR", () => { var s = MakeText(EditorStyles.label, 0, Text, FontStyle.Normal); s.alignment = TextAnchor.MiddleRight; return s; });
        public static GUIStyle RichBold => Style("richB", () => MakeText(EditorStyles.boldLabel, 0, Text, FontStyle.Bold));
        public static GUIStyle MiniWrap => Style("miniwrap", () => { var s = MakeText(EditorStyles.miniLabel, 0, TextDim, FontStyle.Normal); s.wordWrap = true; return s; });
        public static GUIStyle LinkText => Style("link", () => { var s = MakeText(EditorStyles.label, 0, Accent, FontStyle.Normal); s.hover.textColor = Color.Lerp(Accent, Color.white, 0.3f); return s; });
        public static GUIStyle BoldFoldout => Style("boldfold", () => new GUIStyle(EditorStyles.foldout) { fontStyle = FontStyle.Bold, fontSize = 12 });

        private static GUIStyle MakeText(GUIStyle from, int size, Color color, FontStyle font)
        {
            var s = new GUIStyle(from) { richText = true, fontStyle = font };
            if (size > 0) s.fontSize = size;
            s.normal.textColor = s.hover.textColor = s.focused.textColor = s.active.textColor = color;
            return s;
        }

        public static GUIStyle AccentButtonStyle => Style("bgaccent", () =>
        {
            var s = new GUIStyle(EditorStyles.boldLabel) { alignment = TextAnchor.MiddleCenter, fixedHeight = 32, fontSize = 13, border = new RectOffset(6, 6, 6, 6), margin = new RectOffset(0, 0, 4, 4) };
            s.normal.background = Rounded(Accent, Accent, 4);
            s.hover.background = Rounded(Color.Lerp(Accent, Color.white, 0.15f), Color.Lerp(Accent, Color.white, 0.15f), 4);
            s.active.background = Rounded(Color.Lerp(Accent, Color.black, 0.15f), Color.Lerp(Accent, Color.black, 0.15f), 4);
            s.normal.textColor = s.hover.textColor = s.active.textColor = OnAccent;
            return s;
        });

        public static GUIStyle SmallButtonStyle => Style("bgsmall", () =>
        {
            Color fill = Dark ? Rgb(0x252525) : Rgb(0xEDEDED), line = Dark ? Rgb(0x414141) : Rgb(0xA0A0A0);
            var s = new GUIStyle(EditorStyles.miniLabel) { alignment = TextAnchor.MiddleCenter, fixedHeight = 20, padding = new RectOffset(8, 8, 2, 2), border = new RectOffset(6, 6, 6, 6), margin = new RectOffset(2, 2, 2, 2) };
            s.normal.background = Rounded(fill, line, 4);
            s.hover.background = Rounded(Color.Lerp(fill, Color.white, 0.06f), Color.Lerp(line, Color.white, 0.1f), 4);
            s.active.background = Rounded(Color.Lerp(fill, Color.black, 0.1f), line, 4);
            s.normal.textColor = s.hover.textColor = s.active.textColor = Dark ? Rgb(0xEEEEEE) : Rgb(0x1E1E1E);
            return s;
        });

        public static GUIStyle RowStyle => Style("row", () =>
        {
            var s = MakeText(EditorStyles.label, 0, Text, FontStyle.Normal);
            s.padding = new RectOffset(14, 8, 0, 0);
            s.alignment = TextAnchor.MiddleLeft;
            return s;
        });

        public static GUIStyle RowSelectedStyle => Style("rowSel", () =>
        {
            var s = new GUIStyle(RowStyle);
            s.normal.textColor = s.hover.textColor = s.active.textColor = Accent;
            return s;
        });

        public static GUIStyle IconTextStyle => Style("icontext", () =>
        {
            var s = MakeText(EditorStyles.label, 13, TextDim, FontStyle.Normal);
            s.alignment = TextAnchor.MiddleCenter;
            s.hover.textColor = Text;
            return s;
        });

        // -- Controls ---------------------------------------------------------------------------------------

        public static void PageBackground(Rect position) => EditorGUI.DrawRect(new Rect(0, 0, position.width, position.height), Background);

        public static bool AccentButton(GUIContent content, params GUILayoutOption[] options)
        {
            var rect = GUILayoutUtility.GetRect(content, AccentButtonStyle, options);
            EditorGUIUtility.AddCursorRect(rect, MouseCursor.Link);
            return GUI.Button(rect, content, AccentButtonStyle);
        }

        public static bool SmallButton(string text, string tooltip = null)
        {
            var content = new GUIContent(text, tooltip);
            var rect = GUILayoutUtility.GetRect(content, SmallButtonStyle, GUILayout.ExpandWidth(false));
            return GUI.Button(rect, content, SmallButtonStyle);
        }

        public static bool Link(string text, string tooltip = null)
        {
            var content = new GUIContent(text, tooltip);
            var rect = GUILayoutUtility.GetRect(content, LinkText, GUILayout.ExpandWidth(false));
            EditorGUIUtility.AddCursorRect(rect, MouseCursor.Link);
            return GUI.Button(rect, content, LinkText);
        }

        /// <summary>A pill switch: the accent track with the knob right when on.</summary>
        public static bool Switch(Rect rect, bool on, string tooltip = null)
        {
            int id = GUIUtility.GetControlID(FocusType.Passive, rect);
            var e = Event.current;
            if (e.type == EventType.MouseDown && e.button == 0 && rect.Contains(e.mousePosition))
            {
                on = !on;
                GUI.changed = true;
                e.Use();
            }
            else if (e.type == EventType.Repaint)
            {
                var old = GUI.color;
                GUI.color = on ? Accent : SwitchOff;
                GUI.DrawTexture(rect, Capsule(144, 72), ScaleMode.StretchToFill);
                float k = rect.height - 4f;
                GUI.color = Color.white;
                GUI.DrawTexture(new Rect(on ? rect.xMax - k - 2f : rect.x + 2f, rect.y + 2f, k, k), Capsule(64, 64), ScaleMode.StretchToFill);
                GUI.color = old;
            }
            if (tooltip != null) GUI.Label(rect, new GUIContent("", tooltip));
            EditorGUIUtility.AddCursorRect(rect, MouseCursor.Link);
            return on;
        }

        /// <summary>Three short lines: the grip a card is dragged by.</summary>
        public static void Grip(Rect rect)
        {
            if (Event.current.type != EventType.Repaint) return;
            float w = Mathf.Min(10f, rect.width), x = rect.x + (rect.width - w) * 0.5f, y = rect.y + rect.height * 0.5f - 4f;
            for (int i = 0; i < 3; i++) EditorGUI.DrawRect(new Rect(x, y + i * 3.5f, w, 1.2f), TextDim);
            EditorGUIUtility.AddCursorRect(rect, MouseCursor.Pan);
        }

        public static void Header(string title, string subtitle)
        {
            GUILayout.Space(2);
            EditorGUILayout.LabelField(title, TitleText);
            if (!string.IsNullOrEmpty(subtitle)) EditorGUILayout.LabelField(subtitle, DimText);
        }

        public static bool Foldout(bool open, string text) => EditorGUILayout.Foldout(open, text, true);

        // -- VRChat performance ranks ------------------------------------------------------------------------

        public static readonly string[] Ranks = { "Excellent", "Good", "Medium", "Poor", "VeryPoor" };

        public static Color RankColor(string rank)
        {
            switch (rank)
            {
                case "Excellent": return Dark ? Rgb(0x2ED573) : Rgb(0x17924A);
                case "Good": return Dark ? Rgb(0xA3DC5A) : Rgb(0x4E8A12);
                case "Medium": return Dark ? Rgb(0xFFD166) : Rgb(0xA87700);
                case "Poor": return Dark ? Rgb(0xFF9F43) : Rgb(0xC25E00);
                case "VeryPoor": return Dark ? Rgb(0xFF4D4D) : Rgb(0xC62828);
                default: return TextDim;
            }
        }

        public static string RankText(string rank) => rank == null ? "Unranked" : rank == "VeryPoor" ? "Very Poor" : rank;
        public static string RankRich(string rank) => Colored(RankText(rank), RankColor(rank));

        // -- Calls ------------------------------------------------------------------------------------------

        /// <summary>A progress bar with a cancel button while the call runs; its error once it failed.</summary>
        public static void CallStatus(McpToolCall call, string what)
        {
            if (call == null) return;
            if (call.Running)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    var rect = GUILayoutUtility.GetRect(18, 20, GUILayout.ExpandWidth(true));
                    float fraction = call.Fraction.HasValue ? (float)call.Fraction.Value : Mathf.Repeat((float)EditorApplication.timeSinceStartup * 0.25f, 1f);
                    EditorGUI.ProgressBar(rect, fraction, what + ": " + (call.Progress ?? call.Status) + "  (" + call.Seconds + " s)");
                    if (call.Cancellable && SmallButton("Cancel")) McpToolClient.Cancel(call);
                }
                return;
            }
            if (!call.Ok) EditorGUILayout.HelpBox(what + " failed: " + call.Error, MessageType.Error);
        }

        // -- A JSON answer as foldouts ----------------------------------------------------------------------

        private static readonly Dictionary<string, bool> _open = new Dictionary<string, bool>();

        public static void Json(JToken token, string label, string key, int openLevels = 1, int depth = 0)
        {
            if (token is JObject o)
            {
                if (!Fold(key, label + "  {" + o.Count + "}", depth < openLevels)) return;
                EditorGUI.indentLevel++;
                foreach (var p in o.Properties()) Json(p.Value, p.Name, key + "/" + p.Name, openLevels, depth + 1);
                EditorGUI.indentLevel--;
                return;
            }
            if (token is JArray a)
            {
                if (a.Count == 0) { EditorGUILayout.LabelField(label, "[ ]"); return; }
                if (a.All(x => x is JValue) && a.Count <= 8)
                {
                    EditorGUILayout.LabelField(label, string.Join(", ", a.Select(x => x.ToString())), MiniWrap);
                    return;
                }
                if (!Fold(key, label + "  [" + a.Count + "]", depth < openLevels)) return;
                EditorGUI.indentLevel++;
                int shown = Math.Min(a.Count, 200);
                for (int i = 0; i < shown; i++) Json(a[i], ItemLabel(a[i], i), key + "/" + i, openLevels, depth + 1);
                if (a.Count > shown) EditorGUILayout.LabelField("... " + (a.Count - shown) + " more");
                EditorGUI.indentLevel--;
                return;
            }
            string text = token == null || token.Type == JTokenType.Null ? "-" : token.ToString();
            var rect = EditorGUILayout.GetControlRect(true, text.Length > 80 ? EditorGUIUtility.singleLineHeight * 2 : EditorGUIUtility.singleLineHeight);
            var field = EditorGUI.PrefixLabel(rect, new GUIContent(label));
            EditorGUI.SelectableLabel(field, text, MiniWrap);
        }

        private static string ItemLabel(JToken item, int i)
        {
            if (item is JObject o)
                foreach (string k in new[] { "step", "name", "path", "renderer", "case", "texture", "bone", "slot", "group" })
                    if (o[k] is JValue v) return "#" + i + "  " + v;
            return "#" + i;
        }

        private static bool Fold(string key, string label, bool openByDefault)
        {
            if (!_open.TryGetValue(key, out bool open)) open = openByDefault;
            bool now = EditorGUILayout.Foldout(open, label, true);
            _open[key] = now;
            return now;
        }
    }

    /// <summary>
    /// Base of the windows under OTT Labs/MCP Tools: each groups the MCP features of one area behind a form and calls
    /// them through <see cref="McpToolClient"/>.
    /// </summary>
    internal abstract class McpToolWindow : EditorWindow
    {
        public const string Menu = "OTT Labs/";

        protected virtual void OnInspectorUpdate()
        {
            if (Busy) Repaint();
        }

        protected virtual bool Busy => false;
    }

    /// <summary>Base of the dialogs the tool windows open (a summary, a prompt).</summary>
    internal abstract class McpToolDialog : EditorWindow
    {
    }
}
