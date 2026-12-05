using System;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace OTTLabs.Editor.MCP
{
    /// <summary>
    /// A handler that answers on a later editor frame registers a deferral here and returns null. Whoever called the
    /// handler takes it right after (the MCP server for its requests, jobs and pipelines; the tool windows for theirs)
    /// and polls it once per editor update until it is done, cancelled or past its deadline. Main thread only.
    /// </summary>
    internal static class OTTLabsMCPDeferrals
    {
        /// <summary>The ceiling a caller that sets none applies, in seconds.</summary>
        internal const float DefaultCeilingSeconds = 55f;

        private static DeferredOp _pending;

        /// <summary>
        /// The longest wait the handler running now may register, in seconds. Its caller sets it before the handler
        /// and restores it after: a REST request keeps 55 s (or its X-OTT-Wait-Seconds), a streaming MCP caller the
        /// configured maximum, a tool window as long as the work takes.
        /// </summary>
        internal static float CeilingSeconds = DefaultCeilingSeconds;

        /// <summary>
        /// Postpone the calling handler's answer until <paramref name="isDone"/> returns true or
        /// <paramref name="timeoutSec"/> elapses. The handler's own return value is ignored once this is called.
        /// </summary>
        public static void Defer(Func<bool> isDone, Func<string> buildResult, float timeoutSec, Func<string> onTimeout = null)
        {
            var context = McpRequestContext.Current;
            float ceiling = CeilingSeconds;
            _pending = new DeferredOp
            {
                IsDone           = McpRequestContext.Bind(context, isDone),
                BuildResult      = McpRequestContext.Bind(context, buildResult),
                OnTimeout        = McpRequestContext.Bind(context, onTimeout),
                Deadline         = EditorApplication.timeSinceStartup + Mathf.Min(timeoutSec, ceiling),
                Context          = context,
                RequestedSeconds = timeoutSec,
                CeilingSeconds   = ceiling,
                Clamped          = timeoutSec > ceiling,
            };
        }

        /// <summary>
        /// Defer with a status line: <paramref name="progressMessage"/> is evaluated on the main thread once per editor
        /// tick and shipped with progress notifications or shown in the tool window.
        /// </summary>
        public static void Defer(Func<bool> isDone, Func<string> buildResult, float timeoutSec,
                                 Func<string> onTimeout, Func<string> progressMessage)
        {
            Defer(isDone, buildResult, timeoutSec, onTimeout, progressMessage, null);
        }

        /// <summary>
        /// Defer with a status line and an abort hook: <paramref name="onCancel"/> runs on the main thread when the
        /// caller gives up (an MCP cancellation, a dropped stream, the Cancel button of a tool window).
        /// </summary>
        public static void Defer(Func<bool> isDone, Func<string> buildResult, float timeoutSec,
                                 Func<string> onTimeout, Func<string> progressMessage, Action onCancel)
        {
            Defer(isDone, buildResult, timeoutSec, onTimeout);
            _pending.ProgressMessage = McpRequestContext.Bind(_pending.Context, progressMessage);
            _pending.OnCancel        = McpRequestContext.Bind(_pending.Context, onCancel);
        }

        /// <summary>True when the handler that just ran registered a deferral nobody took yet.</summary>
        internal static bool HasPending => _pending != null;

        /// <summary>The deferral the handler that just ran registered, or null; it is no longer pending after this.</summary>
        internal static DeferredOp TakePending()
        {
            var op = _pending;
            _pending = null;
            return op;
        }

        /// <summary>Forget a pending deferral without running its abort hook (before a handler starts).</summary>
        internal static void ClearPending() => _pending = null;

        /// <summary>
        /// Drop the deferral a handler just registered and run its abort hook, so work it already started stops rather
        /// than being left behind. True when one was pending.
        /// </summary>
        internal static bool CancelPending()
        {
            var op = _pending;
            if (op == null) return false;
            _pending = null;
            if (op.OnCancel != null)
            {
                try { op.OnCancel(); }
                catch (Exception ex) { Debug.LogWarning("[OTTLabsMCP] Cancel hook of a dropped deferral failed: " + ex.Message); }
            }
            return true;
        }
    }

    /// <summary>
    /// A postponed HTTP response. A handler registers one via <see cref="OTTLabsMCPDeferrals.Defer(System.Func{bool}, System.Func{string}, float, System.Func{string})"/>
    /// when its result depends on an async editor operation (build, bake, compile). The server
    /// polls <see cref="IsDone"/> on later frames so editor update ticks keep flowing while the
    /// HTTP caller blocks on the request, then sends <see cref="BuildResult"/> (or
    /// <see cref="OnTimeout"/>) once finished or the <see cref="Deadline"/> elapses.
    /// </summary>
    internal class DeferredOp
    {
        public Func<bool> IsDone;
        public Func<string> BuildResult;
        public Func<string> OnTimeout;         // optional; default = generic timeout error
        public double Deadline;                 // EditorApplication.timeSinceStartup deadline

        /// <summary>Optional status line for progress notifications; evaluated on the main thread.</summary>
        public Func<string> ProgressMessage;

        /// <summary>Last value <see cref="ProgressMessage"/> produced; read by the listener thread.</summary>
        public volatile string LastProgress;

        /// <summary>
        /// Optional abort hook, run on the main thread when the peer cancels. An operation with a
        /// Cancel() API of its own (a lightmap bake, an occlusion bake) should call it here.
        /// </summary>
        public Action OnCancel;

        /// <summary>The request context of the handler that deferred; the callbacks above run under it.</summary>
        public McpRequestContext Context;

        /// <summary>The wait the handler asked for, the ceiling in force when it deferred, and whether that cut it.</summary>
        public float RequestedSeconds;
        public float CeilingSeconds;
        public bool Clamped;
    }
}
