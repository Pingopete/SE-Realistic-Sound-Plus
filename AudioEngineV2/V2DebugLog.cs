using System;
using System.Globalization;
using System.IO;
using System.Text;
using RealisticSoundPlus.Patches;
using VRage.Utils;

namespace RealisticSoundPlus.AudioEngineV2
{
    internal static class V2DebugLog
    {
        private static readonly TimeSpan WriteInterval = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(250);
        private const long MaxLogBytes = 2 * 1024 * 1024;
        private const int MaxBufferedLinesBeforeForcedFlush = 4096;

        private static DateTime _lastWriteUtc = DateTime.MinValue;
        private static DateTime _lastFlushUtc = DateTime.MinValue;
        private static bool _disabled;

        // Buffered writer. Lines are appended to an in-memory buffer (cheap, lock-guarded) and flushed to disk in
        // batches on the periodic Update() tick, instead of one synchronous open-append-flush-close - plus a
        // Directory.CreateDirectory, a `new FileInfo` size stat, and several path-string allocations - PER event.
        // At tens of events/frame on a busy base that per-event file I/O was a real main-thread hitch; this collapses
        // it to ~4 batched writes/sec. Output content and ordering are unchanged. Locking matters because some log
        // sites (XAPO live-custom-dsp) run on the audio thread, not just the main thread.
        private static readonly object _bufferLock = new object();
        private static readonly object _flushLock = new object();
        private static readonly StringBuilder _buffer = new StringBuilder(16384);
        private static int _bufferedLines;
        private static string _cachedPath;
        private static string _cachedDirectory;
        private static bool _directoryEnsured;
        private static long _currentFileBytes = -1L;

        public static string Path
        {
            get
            {
                if (_cachedPath == null)
                    EnsurePathResolved();
                return _cachedPath;
            }
        }

        private static void EnsurePathResolved()
        {
            if (_cachedPath != null)
                return;
            string dir = System.IO.Path.GetDirectoryName(SettingsManager.ConfigPath);
            _cachedDirectory = dir;
            _cachedPath = System.IO.Path.Combine(dir, "RealisticSoundPlus-v2-debug.log");
        }

        public static void ResetForSession(string reason)
        {
            _lastWriteUtc = DateTime.MinValue;
            WriteEvent("session", reason);
        }

        public static void Update()
        {
            if (_disabled || !SettingsManager.Current.V2DebugLogEnabled)
                return;

            DateTime now = DateTime.UtcNow;
            if (now - _lastWriteUtc >= WriteInterval)
            {
                _lastWriteUtc = now;
                WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:o} | {1} | {2} | engineFilter={3} | playerEnv={4} | playerFilter={5} | envAmbience={6} | blockPerf={7} | auxPerf={8} | dezip={9} | reposition={10} | {11}",
                    now,
                    AudioDiagnostics.FormatGlobal(),
                    AudioEngineV2Runtime.FormatDebugLine(),
                    V2EngineFilterTelemetry.FormatSummary(),
                    V2PlayerEnvironmentTelemetry.FormatSummary(),
                    V2PlayerFilterRuntime.FormatSummary(),
                    EnvironmentAmbiencePatch.FormatSummary(),
                    V2BlockSoundSourceResolver.FormatPerfSummary(),
                    V2AuxSourceOcclusionTelemetry.FormatPerfSummary(),
                    RspDynamicAudioFilters.FormatSmoothingSummary(),
                    V2BlockEmitterReposition.FormatSummary(),
                    SettingsManager.Summary()));
            }

            if (now - _lastFlushUtc >= FlushInterval)
            {
                _lastFlushUtc = now;
                Flush();
            }
        }

        public static void WriteEvent(string kind, string message)
        {
            if (_disabled || !SettingsManager.Current.V2DebugLogEnabled)
                return;

            WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "{0:o} | event={1} | {2}",
                DateTime.UtcNow,
                kind ?? "unknown",
                message ?? string.Empty));
        }

        private static void WriteLine(string line)
        {
            bool forceFlush;
            lock (_bufferLock)
            {
                _buffer.Append(line).Append(Environment.NewLine);
                _bufferedLines++;
                forceFlush = _bufferedLines >= MaxBufferedLinesBeforeForcedFlush;
            }

            // Safety valve: if Update() hasn't drained the buffer for a long time (e.g. the periodic tick stalled),
            // flush inline to bound memory. Rare, so the inline I/O cost here is acceptable.
            if (forceFlush)
                Flush();
        }

        public static void FlushNow()
        {
            if (_disabled)
                return;

            Flush();
        }

        private static void Flush()
        {
            string payload;
            lock (_bufferLock)
            {
                if (_buffer.Length == 0)
                    return;
                payload = _buffer.ToString();
                _buffer.Clear();
                _bufferedLines = 0;
            }

            lock (_flushLock)
            {
                try
                {
                    EnsurePathResolved();
                    if (!_directoryEnsured && !string.IsNullOrWhiteSpace(_cachedDirectory))
                    {
                        Directory.CreateDirectory(_cachedDirectory);
                        _directoryEnsured = true;
                    }

                    if (_currentFileBytes < 0L)
                        _currentFileBytes = File.Exists(_cachedPath) ? new FileInfo(_cachedPath).Length : 0L;

                    if (_currentFileBytes >= MaxLogBytes)
                    {
                        RotateNow();
                        _currentFileBytes = 0L;
                    }

                    File.AppendAllText(_cachedPath, payload);
                    _currentFileBytes += Encoding.UTF8.GetByteCount(payload);
                }
                catch (Exception ex)
                {
                    _disabled = true;
                    MyLog.Default.WriteLineAndConsole("[RealisticSoundPlus] Disabling V2 debug log after error: " + ex);
                }
            }
        }

        private static void RotateNow()
        {
            try
            {
                if (!File.Exists(_cachedPath))
                    return;
                string oldPath = _cachedPath + ".old";
                if (File.Exists(oldPath))
                    File.Delete(oldPath);
                File.Move(_cachedPath, oldPath);
            }
            catch
            {
            }
        }
    }
}
