using System;
using System.Collections.Generic;
using System.Globalization;
using Sandbox.Game.Entities;
using VRageMath;
using VRageRender;

namespace RealisticSoundPlus.AudioEngineV2
{
    // Repositions a blocked block-sound emitter toward its weight-blended target (between the real block and the
    // doorway portal, computed in the aux telemetry) so it localises to where the sound actually arrives.
    // Direction comes from the target; the matching distance attenuation is carried by the aux gain
    // (VolumeMultiplier), so the emitter sits at a real point (Option B), not a fictitious far one.
    //
    // The position is TEMPORALLY SMOOTHED: Current eases toward the latest target by one EMA
    // (PlayerFilterBlockRepositionSlewMs) so the emitter glides between target positions instead of snapping in
    // grid cells. It is NOT a slide out from the block - the first placement snaps to the target, then only
    // subsequent target MOVEMENT is smoothed.
    //
    // Crucially the target is DEBOUNCED: a target is held for a window after the last active request, so a one-
    // frame drop in the air path (the cause of the old slide-to-source-and-pop churn) no longer releases the
    // emitter. Only a sustained loss eases it home and then hands it back with SetPosition(null). Disjoint from
    // thruster emitters.
    //
    // MOVING GRIDS: everything held between requests (home, target, smoothed position) is stored in the source
    // GRID'S LOCAL FRAME and turned back into a world position each frame with the grid's current matrix. Requests
    // only arrive on the 500 ms voice poll; held as WORLD points, a ship doing 394 m/s left them up to ~200 m behind
    // before the next request snapped them forward - emitters streaming off astern and popping back, their volume
    // pulsing with the distance. In the grid's frame they simply ride along. (A source with no grid stays in world
    // space, as before.)
    internal static class V2BlockEmitterReposition
    {
        private sealed class State
        {
            public MyCubeGrid Grid;         // frame the three points below live in; null = world space
            public Vector3D RealSource;     // block position (home / restore reference)
            public Vector3D Target;         // latest blended target requested while active
            public Vector3D Current;        // smoothed position actually written
            public bool Placed;             // Current has been seeded (snap-on-first)
            public DateTime LastTargetUtc;  // last active (valid-target) request
            public DateTime LastRequestUtc; // last time the voice was seen at all
            public string Name;             // cue name, for the debug overlay label
        }

        private const double FrameMs = 1000.0 / 60.0;
        private const double ReleaseEpsilonSq = 0.05 * 0.05;            // 5 cm "eased home" threshold

        // ROOT CAUSE of the ~500 ms synchronised snap-to-origin: this manager is fed by AudioVoiceCatalog.Update(),
        // which re-records every live voice (re-issuing Request for every block emitter) on a fixed 500 ms POLL -
        // not every frame. So a fresh target only arrives every ~500 ms, in lockstep across all emitters. If the
        // "target held" window were shorter than that poll interval, the target would lapse in the gap, the
        // emitter would ease toward its origin block, then snap back when the next poll re-issued the target: a
        // 500 ms, perfectly synchronised rubberband on EVERY emitter, independent of motion (the old 400 ms hold
        // did exactly this). The hold windows MUST exceed the poll cadence, so derive them from it directly.
        private static readonly TimeSpan TargetHold = TimeSpan.FromTicks(AudioVoiceCatalog.PollInterval.Ticks * 3 / 2);  // 1.5 polls: bridges the gap + one inactive blip
        private static readonly TimeSpan StaleAfter = TimeSpan.FromTicks(AudioVoiceCatalog.PollInterval.Ticks * 5 / 2);  // 2.5 polls: release only after ~2 missed polls
        private static readonly TimeSpan ReleaseGrace = TimeSpan.FromMilliseconds(250);

        private static readonly Dictionary<MyEntity3DSoundEmitter, State> Tracked =
            new Dictionary<MyEntity3DSoundEmitter, State>();
        private static readonly List<MyEntity3DSoundEmitter> Scratch = new List<MyEntity3DSoundEmitter>(16);

        private static int _activeCount;
        private static long _appliedFrames;
        private static long _released;

        public static int ActiveCount => _activeCount;

        // Sound-ledger readout: where this emitter is currently being placed, in WORLD space (false = not repositioned).
        public static bool TryGetPlacement(MyEntity3DSoundEmitter emitter, out Vector3D current, out Vector3D realSource)
        {
            current = Vector3D.Zero;
            realSource = Vector3D.Zero;
            if (emitter == null || !Tracked.TryGetValue(emitter, out State state) || state == null || !state.Placed)
                return false;

            current = ToWorld(state.Grid, state.Current);
            realSource = ToWorld(state.Grid, state.RealSource);
            return true;
        }

        // Called from the aux apply path whenever a block source is (re)evaluated. realSource is the live block
        // position and target the blended reposition point, both WORLD positions valid for this frame.
        public static void Request(MyEntity3DSoundEmitter emitter, Vector3D realSource, Vector3D target, bool active, DateTime now, string name = null)
        {
            if (emitter == null)
                return;

            if (!Tracked.TryGetValue(emitter, out State state))
            {
                if (!active)
                    return; // nothing to track for an untracked, inactive source
                state = new State();
                Tracked[emitter] = state;
            }

            MyCubeGrid grid = ResolveGrid(emitter);
            if (!ReferenceEquals(grid, state.Grid))
            {
                // The frame changed (pooled emitter moved to another grid, grid split/merged): the held points mean
                // nothing in the new frame, so re-seed from this request.
                state.Grid = grid;
                state.Placed = false;
            }

            state.RealSource = ToLocal(grid, realSource);
            state.LastRequestUtc = now;
            if (!string.IsNullOrEmpty(name))
                state.Name = name;
            if (active)
            {
                state.Target = ToLocal(grid, target);
                state.LastTargetUtc = now;
            }
        }

        // Per-frame: ease each tracked emitter toward its held target (or home when the target has lapsed) and
        // release any that have eased home, gone stale, or stopped playing.
        public static void Update()
        {
            if (Tracked.Count == 0)
            {
                _activeCount = 0;
                return;
            }

            DateTime now = DateTime.UtcNow;
            float slewMs = Math.Max(1f, SettingsManager.Current?.PlayerFilterBlockRepositionSlewMs ?? 120f);
            float alpha = Clamp01(1f - (float)Math.Exp(-FrameMs / slewMs));

            Scratch.Clear();
            int active = 0;

            foreach (KeyValuePair<MyEntity3DSoundEmitter, State> pair in Tracked)
            {
                MyEntity3DSoundEmitter emitter = pair.Key;
                State state = pair.Value;

                if (emitter == null || !IsLive(emitter) || now - state.LastRequestUtc > StaleAfter
                    || (state.Grid != null && (state.Grid.MarkedForClose || state.Grid.Closed)))
                {
                    Scratch.Add(emitter);
                    continue;
                }

                bool hasTarget = now - state.LastTargetUtc <= TargetHold; // debounced: bridges brief dropouts
                Vector3D goal = hasTarget ? state.Target : state.RealSource;

                if (!state.Placed)
                {
                    state.Current = goal; // snap to the first placement (no slide out from the block)
                    state.Placed = true;
                }
                else
                {
                    state.Current = Vector3D.Lerp(state.Current, goal, alpha); // single temporal smoothing
                }

                if (hasTarget)
                    active++;
                else if (now - state.LastTargetUtc > TargetHold + ReleaseGrace
                    && Vector3D.DistanceSquared(state.Current, state.RealSource) < ReleaseEpsilonSq)
                {
                    Scratch.Add(emitter); // eased home and target long gone -> release
                    continue;
                }

                try
                {
                    emitter.SetPosition(ToWorld(state.Grid, state.Current));
                    // Leave the velocity to the engine (the block's grid velocity, zero on a static base). Forcing it
                    // to zero was right only on a static grid: on a moving ship it told the engine the emitter was
                    // standing still while the listener did hundreds of m/s - a huge false Doppler shift.
                    emitter.SetVelocity(null);
                    _appliedFrames++;
                }
                catch
                {
                    Scratch.Add(emitter);
                }
            }

            for (int i = 0; i < Scratch.Count; i++)
            {
                MyEntity3DSoundEmitter emitter = Scratch[i];
                if (emitter == null)
                    continue;
                if (Tracked.Remove(emitter))
                {
                    RestoreSafe(emitter);
                    _released++;
                }
            }

            _activeCount = active;
        }

        // Debug: draw the portal symbol at the ACTUAL smoothed emitter position (where you hear it), so the
        // temporal smoothing is what the overlay shows - not the raw quantised target.
        private static readonly Color PortalSymbolColor = new Color(255, 110, 230, 240);

        public static void DrawActive()
        {
            if (Tracked.Count == 0)
                return;

            foreach (KeyValuePair<MyEntity3DSoundEmitter, State> pair in Tracked)
            {
                State s = pair.Value;
                if (!s.Placed)
                    continue;
                Vector3D world = ToWorld(s.Grid, s.Current);
                MyRenderProxy.DebugDrawSphere(world, 0.20f, PortalSymbolColor, 0.95f, false, false, false, false);
                if (!string.IsNullOrEmpty(s.Name))
                    MyRenderProxy.DebugDrawText3D(world + Vector3D.Up * 0.30, s.Name, PortalSymbolColor, 0.55f, false);
            }
        }

        public static void Release(MyEntity3DSoundEmitter emitter)
        {
            if (emitter == null)
                return;
            if (Tracked.Remove(emitter))
            {
                RestoreSafe(emitter);
                _released++;
            }
        }

        public static void Reset()
        {
            Scratch.Clear();
            foreach (KeyValuePair<MyEntity3DSoundEmitter, State> pair in Tracked)
                Scratch.Add(pair.Key);
            for (int i = 0; i < Scratch.Count; i++)
                RestoreSafe(Scratch[i]);

            Tracked.Clear();
            Scratch.Clear();
            _activeCount = 0;
            _appliedFrames = 0;
            _released = 0;
        }

        public static string FormatSummary()
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "active={0} tracked={1} frames={2} released={3}",
                _activeCount,
                Tracked.Count,
                _appliedFrames,
                _released);
        }

        // The grid whose frame the emitter's points should ride in: the block's grid, or the grid itself.
        private static MyCubeGrid ResolveGrid(MyEntity3DSoundEmitter emitter)
        {
            try
            {
                object entity = emitter.Entity;
                MyCubeGrid grid = (entity as MyCubeBlock)?.CubeGrid ?? entity as MyCubeGrid;
                return grid != null && !grid.MarkedForClose ? grid : null;
            }
            catch
            {
                return null;
            }
        }

        private static Vector3D ToLocal(MyCubeGrid grid, Vector3D world)
        {
            return grid == null ? world : Vector3D.Transform(world, grid.PositionComp.WorldMatrixNormalizedInv);
        }

        private static Vector3D ToWorld(MyCubeGrid grid, Vector3D local)
        {
            return grid == null ? local : Vector3D.Transform(local, grid.WorldMatrix);
        }

        private static void RestoreSafe(MyEntity3DSoundEmitter emitter)
        {
            if (emitter == null)
                return;
            try
            {
                emitter.SetPosition(null);
                emitter.SetVelocity(null);
            }
            catch
            {
            }
        }

        private static bool IsLive(MyEntity3DSoundEmitter emitter)
        {
            try
            {
                return emitter.IsPlaying;
            }
            catch
            {
                return false;
            }
        }

        private static float Clamp01(float v)
        {
            if (v <= 0f)
                return 0f;
            return v >= 1f ? 1f : v;
        }
    }
}
