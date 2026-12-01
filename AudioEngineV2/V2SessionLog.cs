using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using VRage.Utils;
using VRageMath;

namespace RealisticSoundPlus.AudioEngineV2
{
    // Minimal allocation-light JSON object builder for the session log (one object per line). Hand-rolled so the
    // plugin takes no serializer dependency; only what the ledger needs: strings, numbers, bools, vectors, nesting.
    internal sealed class V2Json
    {
        private static readonly string[] NumberFormats = { "0", "0.#", "0.##", "0.###", "0.####" };
        private readonly StringBuilder _sb = new StringBuilder(1024);
        private bool _needComma;

        public V2Json Begin(string type, double ts)
        {
            _sb.Clear();
            _sb.Append('{');
            _needComma = false;
            S("t", type);
            N("ts", ts, 3);
            return this;
        }

        public string End()
        {
            _sb.Append('}');
            return _sb.ToString();
        }

        public V2Json Obj(string key)
        {
            Key(key);
            _sb.Append('{');
            _needComma = false;
            return this;
        }

        public V2Json Close()
        {
            _sb.Append('}');
            _needComma = true;
            return this;
        }

        public V2Json S(string key, string value)
        {
            if (value == null)
                return this;

            Key(key);
            AppendString(_sb, value);
            return this;
        }

        public V2Json N(string key, double value, int decimals = 2)
        {
            Key(key);
            if (double.IsNaN(value) || double.IsInfinity(value))
                _sb.Append("null");
            else
                _sb.Append(value.ToString(NumberFormats[decimals < 0 ? 0 : (decimals > 4 ? 4 : decimals)], CultureInfo.InvariantCulture));
            return this;
        }

        public V2Json I(string key, long value)
        {
            Key(key);
            _sb.Append(value.ToString(CultureInfo.InvariantCulture));
            return this;
        }

        public V2Json B(string key, bool value)
        {
            Key(key);
            _sb.Append(value ? "true" : "false");
            return this;
        }

        public V2Json V(string key, Vector3D value)
        {
            Key(key);
            _sb.Append('[')
                .Append(value.X.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                .Append(value.Y.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                .Append(value.Z.ToString("0.#", CultureInfo.InvariantCulture)).Append(']');
            return this;
        }

        private void Key(string key)
        {
            if (_needComma)
                _sb.Append(',');
            _sb.Append('"').Append(key).Append("\":");
            _needComma = true;
        }

        public static void AppendString(StringBuilder sb, string value)
        {
            sb.Append('"');
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < ' ')
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }
    }

    // Per-session structured log (JSON Lines) that the sound ledger writes into, plus the bug-marker captures.
    //
    //   %AppData%\SpaceEngineers\RealisticSoundPlus\sessions\rsp-<stamp>.jsonl          everything, one file per world load
    //   %AppData%\SpaceEngineers\RealisticSoundPlus\sessions\rsp-<stamp>-coverage.json  per-cue coverage report
    //   %AppData%\SpaceEngineers\RealisticSoundPlus\captures\rsp-<stamp>-markNN-*.jsonl  the ~45 s before a mark + 15 s after
    //
    // Unlike the old 2 MB rolling text log this keeps whole sessions (capped per file, oldest sessions pruned) and a
    // capture is never pruned, so "mark 3" stays readable days later. Governed by the existing debug-log toggle.
    internal static class V2SessionLog
    {
        private const long MaxFileChars = 48L * 1024 * 1024;
        private const int KeepSessions = 8;
        private const double RingSeconds = 45.0;
        private const long RingMaxChars = 12L * 1024 * 1024;
        private const double CaptureTailSeconds = 15.0;
        private const double FlushSeconds = 0.5;

        private struct RingLine
        {
            public double Ts;
            public string Line;
        }

        private sealed class Capture
        {
            public string Path;
            public double EndTs;
            public readonly StringBuilder Pending = new StringBuilder(65536);
        }

        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly object Sync = new object();
        private static readonly StringBuilder Pending = new StringBuilder(65536);
        private static readonly Queue<RingLine> Ring = new Queue<RingLine>(4096);
        private static readonly List<Capture> Captures = new List<Capture>();
        private static long _ringChars;
        private static double _t0;
        private static double _lastFlushTs;
        private static StreamWriter _writer;
        private static long _fileChars;
        private static int _part;
        private static string _stamp;
        private static string _sessionReason = "plugin init";
        private static int _markCount;
        private static int _generation;
        private static bool _disabled;

        public static bool Enabled => !_disabled && SettingsManager.Current != null && SettingsManager.Current.V2DebugLogEnabled;

        // Seconds since the current session file began. Every row carries this as "ts".
        public static double Now => Clock.Elapsed.TotalSeconds - _t0;

        // Bumped whenever a new session file starts, so writers know to re-emit their header/keyframe rows.
        public static int Generation => _generation;

        public static string Stamp => _stamp;

        public static string RootDirectory => Path.Combine(Path.GetDirectoryName(SettingsManager.ConfigPath), "RealisticSoundPlus");

        public static string SessionsDirectory => Path.Combine(RootDirectory, "sessions");

        public static string CapturesDirectory => Path.Combine(RootDirectory, "captures");

        public static string CurrentPath => _stamp == null ? null : BuildSessionPath(_stamp, _part);

        // Called on every runtime reset (world load / unload / plugin init). Ends the current file so each world load
        // gets its own; the next Write lazily opens a fresh one.
        public static void StartNewSession(string reason)
        {
            lock (Sync)
            {
                FlushLocked(true);
                CloseWriterLocked();
                Ring.Clear();
                _ringChars = 0;
                Captures.Clear();
                _stamp = null;
                _part = 1;
                _markCount = 0;
                _sessionReason = reason ?? "?";
                _t0 = Clock.Elapsed.TotalSeconds;
                _lastFlushTs = 0.0;
                _generation++;
            }
        }

        public static void Write(string jsonLine)
        {
            if (jsonLine == null || !Enabled)
                return;

            lock (Sync)
            {
                double now = Now;
                Pending.Append(jsonLine).Append('\n');
                Ring.Enqueue(new RingLine { Ts = now, Line = jsonLine });
                _ringChars += jsonLine.Length;
                while (Ring.Count > 0 && (now - Ring.Peek().Ts > RingSeconds || _ringChars > RingMaxChars))
                    _ringChars -= Ring.Dequeue().Line.Length;

                for (int i = 0; i < Captures.Count; i++)
                    Captures[i].Pending.Append(jsonLine).Append('\n');
            }
        }

        // Main-thread tick: batches the buffered rows to disk twice a second (so a crash loses at most ~0.5 s).
        public static void Update()
        {
            if (_disabled)
                return;

            double now = Now;
            if (now - _lastFlushTs < FlushSeconds)
                return;

            lock (Sync)
            {
                _lastFlushTs = now;
                FlushLocked(false);
            }
        }

        // Starts a capture file seeded with everything in the ring (the last ~45 s) and keeps appending for a further
        // 15 s. Returns the capture path; the caller writes the mark row + a forced full snapshot right after, which
        // land in the capture because it is already active.
        public static string BeginCapture(string note, out int number)
        {
            number = 0;
            if (!Enabled)
                return null;

            lock (Sync)
            {
                EnsureOpenLocked();
                if (_stamp == null)
                    return null;

                number = ++_markCount;
                Capture capture = new Capture
                {
                    Path = Path.Combine(CapturesDirectory, string.Format(
                        CultureInfo.InvariantCulture,
                        "rsp-{0}-mark{1:00}{2}.jsonl",
                        _stamp,
                        number,
                        Slug(note))),
                    EndTs = Now + CaptureTailSeconds
                };

                // Self-identifying header so a capture can be read on its own.
                V2Json header = new V2Json();
                header.Begin("capture", Now)
                    .I("mark", number)
                    .S("note", note ?? string.Empty)
                    .S("session", _stamp)
                    .S("local", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
                    .N("beforeSeconds", RingSeconds, 0)
                    .N("afterSeconds", CaptureTailSeconds, 0)
                    .S("build", DescribeBuild());
                capture.Pending.Append(header.End()).Append('\n');

                foreach (RingLine line in Ring)
                    capture.Pending.Append(line.Line).Append('\n');

                Captures.Add(capture);
                return capture.Path;
            }
        }

        public static void WriteCoverage(string json)
        {
            if (json == null || _disabled)
                return;

            string stamp = _stamp;
            if (stamp == null)
                return;

            try
            {
                Directory.CreateDirectory(SessionsDirectory);
                File.WriteAllText(Path.Combine(SessionsDirectory, "rsp-" + stamp + "-coverage.json"), json, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Disable(ex);
            }
        }

        public static void FlushNow()
        {
            lock (Sync)
            {
                FlushLocked(true);
            }
        }

        private static void FlushLocked(bool finishCaptures)
        {
            if (_disabled)
                return;

            try
            {
                if (Pending.Length > 0)
                {
                    EnsureOpenLocked();
                    if (_writer != null)
                    {
                        _writer.Write(Pending.ToString());
                        _writer.Flush();
                        _fileChars += Pending.Length;
                    }

                    Pending.Clear();
                    if (_fileChars >= MaxFileChars)
                    {
                        CloseWriterLocked();
                        _part++;
                        _fileChars = 0;
                    }
                }

                double now = Now;
                for (int i = Captures.Count - 1; i >= 0; i--)
                {
                    Capture capture = Captures[i];
                    if (capture.Pending.Length > 0)
                    {
                        Directory.CreateDirectory(CapturesDirectory);
                        File.AppendAllText(capture.Path, capture.Pending.ToString(), new UTF8Encoding(false));
                        capture.Pending.Clear();
                    }

                    if (finishCaptures || now >= capture.EndTs)
                        Captures.RemoveAt(i);
                }
            }
            catch (Exception ex)
            {
                Disable(ex);
            }
        }

        private static void EnsureOpenLocked()
        {
            if (_writer != null || _disabled)
                return;

            Directory.CreateDirectory(SessionsDirectory);
            bool newSession = _stamp == null;
            if (newSession)
            {
                _stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                _part = 1;
                PruneOldSessions();
            }

            string path = BuildSessionPath(_stamp, _part);
            _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false), 65536);
            _fileChars = 0;

            V2Json json = new V2Json();
            json.Begin("session", Now)
                .S("utc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture))
                .S("local", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
                .S("stamp", _stamp)
                .I("part", _part)
                .S("reason", _sessionReason)
                .S("build", DescribeBuild());
            _writer.Write(json.End());
            _writer.Write('\n');
        }

        private static void CloseWriterLocked()
        {
            if (_writer == null)
                return;

            try
            {
                _writer.Flush();
                _writer.Dispose();
            }
            catch
            {
            }

            _writer = null;
        }

        private static string BuildSessionPath(string stamp, int part)
        {
            return Path.Combine(SessionsDirectory, part <= 1
                ? "rsp-" + stamp + ".jsonl"
                : "rsp-" + stamp + "-p" + part.ToString(CultureInfo.InvariantCulture) + ".jsonl");
        }

        // Keep the newest KeepSessions sessions (a session = every file sharing one "rsp-<stamp>" prefix). Captures
        // live in their own folder and are never pruned.
        private static void PruneOldSessions()
        {
            try
            {
                string[] files = Directory.GetFiles(SessionsDirectory, "rsp-*");
                SortedDictionary<string, List<string>> byStamp = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
                for (int i = 0; i < files.Length; i++)
                {
                    string name = Path.GetFileName(files[i]);
                    if (name.Length < 19)
                        continue;

                    string stamp = name.Substring(4, 15); // yyyyMMdd-HHmmss
                    if (!byStamp.TryGetValue(stamp, out List<string> list))
                        byStamp[stamp] = list = new List<string>();
                    list.Add(files[i]);
                }

                int remove = byStamp.Count - (KeepSessions - 1);
                foreach (KeyValuePair<string, List<string>> pair in byStamp)
                {
                    if (remove-- <= 0)
                        break;

                    for (int i = 0; i < pair.Value.Count; i++)
                        File.Delete(pair.Value[i]);
                }
            }
            catch
            {
            }
        }

        private static string DescribeBuild()
        {
            // Under the hot-reload bootstrap this assembly is loaded from bytes and has no file location; the bootstrap
            // hands us the build time of the DLL it read instead.
            if (!string.IsNullOrEmpty(Plugin.BuildStamp) && Plugin.BuildStamp != "?")
                return Plugin.BuildStamp + " load#" + Plugin.LoadGeneration.ToString(CultureInfo.InvariantCulture);

            try
            {
                string location = typeof(V2SessionLog).Assembly.Location;
                if (!string.IsNullOrEmpty(location) && File.Exists(location))
                    return File.GetLastWriteTime(location).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            }
            catch
            {
            }

            return "?";
        }

        private static string Slug(string note)
        {
            if (string.IsNullOrWhiteSpace(note))
                return string.Empty;

            StringBuilder sb = new StringBuilder(40);
            sb.Append('-');
            for (int i = 0; i < note.Length && sb.Length < 40; i++)
            {
                char c = char.ToLowerInvariant(note[i]);
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
                    sb.Append(c);
                else if (sb[sb.Length - 1] != '-')
                    sb.Append('-');
            }

            return sb.ToString().TrimEnd('-');
        }

        private static void Disable(Exception ex)
        {
            _disabled = true;
            MyLog.Default.WriteLineAndConsole("[RealisticSoundPlus] Disabling session log after error: " + ex);
        }
    }
}
