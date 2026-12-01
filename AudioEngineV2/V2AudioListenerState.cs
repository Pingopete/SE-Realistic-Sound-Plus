using System;
using System.Reflection;
using RealisticSoundPlus.Patches;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.ModAPI;
using VRage.ModAPI;
using VRageMath;

namespace RealisticSoundPlus.AudioEngineV2
{
    // The one-simulation-step displacement of whatever carries the camera, published once per frame by the listener
    // capture. Zero / absent while stationary or when compensation is off. Read from the game's (possibly parallel)
    // sound-update thread by EmitterPositionLagPatch, so it is handed over as an immutable object reference rather
    // than a three-double struct that could be read half-written.
    internal static class V2MotionLag
    {
        private sealed class Holder
        {
            public readonly Vector3D Offset;

            public Holder(Vector3D offset)
            {
                Offset = offset;
            }
        }

        private static volatile Holder _current;

        public static void Publish(Vector3D offset)
        {
            _current = offset.LengthSquared() > 1e-8 ? new Holder(offset) : null;
        }

        public static void Clear()
        {
            _current = null;
        }

        public static bool TryGetOffset(out Vector3D offset)
        {
            Holder holder = _current;
            if (holder == null)
            {
                offset = Vector3D.Zero;
                return false;
            }

            offset = holder.Offset;
            return true;
        }

        public static double OffsetLength
        {
            get
            {
                Holder holder = _current;
                return holder == null ? 0.0 : holder.Offset.Length();
            }
        }
    }

    internal struct V2AudioListenerState
    {
        private const double SeatInteriorCameraRange = 12.0;
        private const double StableListenerHoldRange = 10.0;
        private static readonly TimeSpan StableListenerHold = TimeSpan.FromMilliseconds(800);
        private static readonly BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static V2AudioListenerState _lastReliableState;
        private static DateTime _lastReliableUtc = DateTime.MinValue;

        public Vector3D Position;
        // The listener position expressed in its OWN grid's local frame (grid-relative). On a moving/flying grid the
        // world Position changes every frame even while seated still; GridLocalPosition stays constant, so movement
        // detection (env stability, air-path recompute) can ask "did I move RELATIVE to the ship?" instead of
        // "did my world coordinate change?" - which is what stops the constant re-probe/flood storm on moving grids.
        // Equals Position when the listener is not on a grid (on foot in the world).
        public Vector3D GridLocalPosition;
        public float Atmosphere;
        public bool InsideShip;
        public bool SeatedInShip;
        public bool VanillaFallback;
        public string RoomName;
        public long GridEntityId;
        public string ModeName;
        public Vector3 MoveInput;
        public bool HasMoveInput;
        public long ContactGridEntityId;
        public string ContactSource;
        public string CharacterMovementState;
        // Continuous feet/seat coupling to ContactLevelGridId, 0..1, with a short attack and a longer release, so
        // gaining or losing contact fades the structure-borne component instead of switching it.
        public float ContactLevel;
        public long ContactLevelGridId;
        // The listener is inside an airtight room of a grid (from the shared interior-air state) with no seat/feet
        // contact - e.g. jetpacking around inside a pressurised ship.
        public bool InCabin;

        public static void ResetStability()
        {
            _lastReliableState = default(V2AudioListenerState);
            _lastReliableUtc = DateTime.MinValue;
            _lagCarrier = null;
            _lagCarrierValid = false;
            _lagOffset = Vector3D.Zero;
            _heldContactGridId = 0L;
            _heldContactSource = null;
            _contactLevel = 0f;
            _contactLevelGridId = 0L;
        }

        // The game's camera position is ONE SIMULATION STEP stale when the plugin reads it: entities (grids, blocks,
        // the character) have already been moved for this frame, the camera has not. At rest that is invisible; at
        // speed the listener sits v/60 behind where it really is relative to the ship - 6.5 m at 390 m/s, measured in
        // the session log as character-vs-camera offset = speed x 0.0164 s, on foot and seated alike. Every listener-
        // relative test then runs from a point that is often OUTSIDE the hull: the oxygen/room probe reads vacuum,
        // occlusion rays start through a wall, the sealing map samples open space - so block sounds flip between
        // muffled and clear (the clicking/popping while flying fast). Advance the camera by one step of the motion
        // of whatever is carrying it, so the listener is consistent with this frame's entity positions.
        //
        // The step is MEASURED, not taken from physics: it is how far the carrier (character on foot, grid when
        // seated) actually moved since the previous update, applied to the camera point as a rigid transform. The
        // first version used Physics.GetVelocityAtPoint, which works for a grid but returns ~0 for a character
        // standing on a moving ship - so on foot nothing was corrected (logged lagM=0, camToChar still ~7 m).
        private const double MinLagStepSq = 0.0003;   // ~1 m/s: below this nothing is touched
        private const double MaxLagStepSq = 60.0 * 60.0; // a jump this big in one step is a teleport, not motion
        private static IMyEntity _lagCarrier;
        private static MatrixD _lagCarrierMatrix;
        private static bool _lagCarrierValid;
        private static long _lagLastMoveTicks;
        private static Vector3D _lagOffset;

        private static Vector3D ResolveListenerPosition()
        {
            Vector3D camera = MyAPIGateway.Session?.Camera?.Position ?? Vector3D.Zero;
            if (camera == Vector3D.Zero || !SettingsManager.Current.MotionLagCompensationEnabled)
            {
                _lagCarrierValid = false;
                _lagOffset = Vector3D.Zero;
                V2MotionLag.Publish(Vector3D.Zero);
                return camera;
            }

            // Capture() runs several times a frame (and from more than one phase of it), so the measurement is keyed
            // to the carrier actually MOVING: a new pose means a new step to measure; the same pose means "same frame,
            // keep the step"; and the same pose for ~3 frames means it has really stopped (or the game is paused).
            Vector3D offset = _lagOffset;
            try
            {
                // Only when the camera rides an entity (character on foot, cockpit/seat, camera block). A free
                // spectator camera moves on its own and has no such lag relative to anything.
                IMyEntity top = (MyAPIGateway.Session?.CameraController as IMyEntity)?.GetTopMostParent();
                long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                if (top == null || top.MarkedForClose)
                {
                    _lagCarrierValid = false;
                    offset = Vector3D.Zero;
                }
                else
                {
                    MatrixD now = top.WorldMatrix;
                    if (!_lagCarrierValid || !ReferenceEquals(top, _lagCarrier))
                    {
                        // New carrier (seat in/out, respawn): nothing to measure against yet.
                        _lagCarrier = top;
                        _lagCarrierMatrix = now;
                        _lagCarrierValid = true;
                        _lagLastMoveTicks = nowTicks;
                        offset = Vector3D.Zero;
                    }
                    else if (now.Translation != _lagCarrierMatrix.Translation
                        || now.Forward != _lagCarrierMatrix.Forward
                        || now.Up != _lagCarrierMatrix.Up)
                    {
                        // Where the (stale) camera point is once carried through the carrier's last step.
                        MatrixD step = MatrixD.Invert(_lagCarrierMatrix) * now;
                        Vector3D candidate = Vector3D.Transform(camera, step) - camera;
                        double lengthSq = candidate.LengthSquared();
                        offset = candidate.IsValid() && lengthSq >= MinLagStepSq && lengthSq <= MaxLagStepSq
                            ? candidate
                            : Vector3D.Zero;
                        _lagCarrierMatrix = now;
                        _lagLastMoveTicks = nowTicks;
                    }
                    else if (nowTicks - _lagLastMoveTicks > System.Diagnostics.Stopwatch.Frequency / 20)
                    {
                        offset = Vector3D.Zero; // unchanged for 50 ms: stationary
                    }
                }
            }
            catch
            {
                _lagCarrierValid = false;
                offset = Vector3D.Zero;
            }

            _lagOffset = offset;
            // The same offset corrects the engine's own emitter positions (EmitterPositionLagPatch).
            V2MotionLag.Publish(offset);
            return camera + _lagOffset;
        }

        public static V2AudioListenerState Capture()
        {
            Vector3D position = ResolveListenerPosition();
            bool controlledShip = TryGetControlledShip(out long controlledGridId, out Vector3D controlledPosition, out Vector3 moveInput, out bool hasMoveInput);
            bool characterGridContact = TryGetCharacterGridContact(out long contactGridId, out string contactSource, out string characterMovementState);
            HoldCharacterContact(position, controlledShip, characterMovementState, ref characterGridContact, ref contactGridId, ref contactSource);
            bool firstPersonCamera = IsFirstPersonCamera();
            bool seatedInteriorCamera = controlledShip && firstPersonCamera && IsCameraNearControlledShip(position, controlledPosition);
            bool vanillaInside = false;
            string roomName = "room=?";
            long gridEntityId = 0L;

            if (VanillaShipEnvironment.TryGetLatest(out VanillaShipEnvironment.Snapshot vanilla))
            {
                vanillaInside = vanilla.InsideShip;
                roomName = vanilla.RoomName;
                gridEntityId = vanilla.GridEntityId;
            }

            if (controlledGridId != 0L)
                gridEntityId = controlledGridId;
            else if (contactGridId != 0L)
                gridEntityId = contactGridId;

            if (characterGridContact && !controlledShip && vanillaInside && !HasUsableVanillaRoom(roomName))
                vanillaInside = false;

            if (controlledShip && !firstPersonCamera)
                vanillaInside = false;

            bool insideShip = vanillaInside || seatedInteriorCamera;
            bool routeActive = insideShip || controlledShip || characterGridContact;
            // No seat, no feet on a grid - but floating inside an airtight room of a ship (jetpack in a pressurised
            // interior). The cabin air still carries the ship's sound, so keep the ship route alive on that grid
            // instead of dropping to vanilla-fallback (which hard-switched the engine audio).
            bool inCabin = false;
            if (!routeActive
                && V2PlayerEnvironmentTelemetry.TryGetInteriorAir(out float cabinAir, out bool cabinRoom, out long cabinGridId)
                && cabinRoom && cabinGridId != 0L && cabinAir > 0.02f)
            {
                inCabin = true;
                routeActive = true;
                if (gridEntityId == 0L)
                    gridEntityId = cabinGridId;
            }

            string modeName = insideShip
                ? (seatedInteriorCamera ? "inside-seat" : "inside-room")
                : (controlledShip ? "outside-seat-camera" : (characterGridContact ? "outside-grid-contact-" + contactSource : (inCabin ? "inside-cabin" : "vanilla-fallback")));
            UpdateContactLevel(characterGridContact, contactGridId);

            Vector3D gridLocalPosition = ResolveGridLocal(gridEntityId, position);

            V2AudioListenerState raw = new V2AudioListenerState
            {
                Position = position,
                GridLocalPosition = gridLocalPosition,
                Atmosphere = ExteriorSoundTransmission.GetAtmosphericPressure(position),
                InsideShip = insideShip,
                SeatedInShip = controlledShip,
                VanillaFallback = !routeActive,
                RoomName = roomName,
                GridEntityId = gridEntityId,
                ModeName = modeName,
                MoveInput = moveInput,
                HasMoveInput = hasMoveInput,
                ContactGridEntityId = contactGridId,
                ContactSource = contactSource,
                CharacterMovementState = characterMovementState,
                ContactLevel = _contactLevel,
                ContactLevelGridId = _contactLevelGridId,
                InCabin = inCabin
            };

            return Stabilize(raw);
        }

        // Transform a world position into the given grid's local frame. A point fixed to the grid (e.g. a seated
        // listener, or a block) has constant local coordinates regardless of how fast the grid flies/rotates, so a
        // grid-local comparison answers "moved relative to the ship?" rather than "world coordinate changed?".
        private static Vector3D ResolveGridLocal(long gridEntityId, Vector3D world)
        {
            if (gridEntityId == 0L)
                return world;

            try
            {
                return ToGridLocal(MyAPIGateway.Entities?.GetEntityById(gridEntityId), world);
            }
            catch
            {
                return world;
            }
        }

        // Public so the block-occlusion probe can re-use the same grid-local transform against a source grid it has
        // already resolved (a source may be on a different grid than the listener). Returns world unchanged if null.
        public static Vector3D ToGridLocal(IMyEntity grid, Vector3D world)
        {
            if (grid == null)
                return world;

            try
            {
                return Vector3D.Transform(world, grid.WorldMatrixNormalizedInv);
            }
            catch
            {
                return world;
            }
        }

        // ---- on-foot contact: hold across jumps, and a continuous level ---------------------------------------
        //
        // "Contact" came straight from the character's movement state, so every jump (Jump -> Falling -> landed) read
        // as contact lost and regained within half a second. Because another rule marks the listener "outside" only
        // WHILE in contact, each jump also flipped inside/outside - two switches per hop, and with them the engine
        // filter route, the hull path and a forced re-convergence of the sealing map.
        //
        // A jump is not a change of situation. Contact is now HELD: while airborne from a jump or a fall for as long
        // as the character stays within the grid's bounds, and for a short release window after any other loss. The
        // contact source name is kept during the hold so the listener mode string does not change either.
        private static readonly TimeSpan ContactReleaseHold = TimeSpan.FromMilliseconds(700);
        private static readonly TimeSpan ContactAirborneMaxHold = TimeSpan.FromSeconds(8);
        private const double ContactHoldGridMargin = 3.0;
        private const float ContactAttackSeconds = 0.12f;
        private const float ContactReleaseSeconds = 0.45f;
        private static long _heldContactGridId;
        private static string _heldContactSource;
        private static DateTime _heldContactUtc = DateTime.MinValue;
        private static float _contactLevel;
        private static long _contactLevelGridId;
        private static DateTime _contactLevelUtc = DateTime.MinValue;

        private static void HoldCharacterContact(Vector3D position, bool controlledShip, string movementState, ref bool contact, ref long gridId, ref string source)
        {
            DateTime now = DateTime.UtcNow;
            if (contact)
            {
                _heldContactGridId = gridId;
                _heldContactSource = source;
                _heldContactUtc = now;
                return;
            }

            if (_heldContactGridId == 0L)
                return;

            // Seated, dead, or no character at all: a held foot contact no longer means anything.
            if (controlledShip || string.IsNullOrWhiteSpace(movementState) || string.Equals(movementState, "Died", StringComparison.OrdinalIgnoreCase))
            {
                _heldContactGridId = 0L;
                return;
            }

            bool airborne = string.Equals(movementState, "Jump", StringComparison.OrdinalIgnoreCase)
                || string.Equals(movementState, "Falling", StringComparison.OrdinalIgnoreCase);
            TimeSpan age = now - _heldContactUtc;
            if (age > (airborne ? ContactAirborneMaxHold : ContactReleaseHold) || !IsWithinGridBounds(_heldContactGridId, position))
            {
                _heldContactGridId = 0L;
                return;
            }

            contact = true;
            gridId = _heldContactGridId;
            source = _heldContactSource;
        }

        private static bool IsWithinGridBounds(long gridEntityId, Vector3D position)
        {
            try
            {
                if (!AudioEngineV2Runtime.TryGetGridById(gridEntityId, out MyCubeGrid grid) || grid == null || grid.MarkedForClose)
                    return false;

                BoundingBoxD bounds = grid.PositionComp.WorldAABB;
                bounds.Inflate(ContactHoldGridMargin);
                return bounds.Contains(position) != ContainmentType.Disjoint;
            }
            catch
            {
                return false;
            }
        }

        // Time-based, so it is safe to call from every Capture() in a frame.
        private static void UpdateContactLevel(bool contact, long gridId)
        {
            DateTime now = DateTime.UtcNow;
            float seconds = _contactLevelUtc == DateTime.MinValue
                ? 0f
                : (float)Math.Max(0.0, Math.Min(0.25, (now - _contactLevelUtc).TotalSeconds));
            _contactLevelUtc = now;

            if (contact)
            {
                // Feet on a different grid: start again rather than carry the old grid's level across.
                if (gridId != _contactLevelGridId)
                {
                    _contactLevelGridId = gridId;
                    _contactLevel = Math.Min(_contactLevel, 0.25f);
                }

                _contactLevel = Math.Min(1f, _contactLevel + seconds / ContactAttackSeconds);
            }
            else
            {
                _contactLevel = Math.Max(0f, _contactLevel - seconds / ContactReleaseSeconds);
                if (_contactLevel <= 0f)
                    _contactLevelGridId = 0L;
            }
        }

        private static V2AudioListenerState Stabilize(V2AudioListenerState raw)
        {
            DateTime now = DateTime.UtcNow;
            if (IsReliableListenerState(raw))
            {
                _lastReliableState = raw;
                _lastReliableUtc = now;
                return raw;
            }

            if (!CanReuseLastReliableState(raw, now))
                return raw;

            V2AudioListenerState stable = raw;
            stable.InsideShip = _lastReliableState.InsideShip;
            stable.SeatedInShip = _lastReliableState.SeatedInShip || raw.SeatedInShip;
            stable.VanillaFallback = false;
            stable.RoomName = _lastReliableState.RoomName;
            stable.GridEntityId = _lastReliableState.GridEntityId;
            stable.GridLocalPosition = ResolveGridLocal(stable.GridEntityId, raw.Position); // keep it in the held grid's frame
            stable.ContactGridEntityId = raw.ContactGridEntityId != 0L ? raw.ContactGridEntityId : _lastReliableState.ContactGridEntityId;
            stable.ContactSource = string.IsNullOrWhiteSpace(raw.ContactSource) ? _lastReliableState.ContactSource : raw.ContactSource;
            stable.ModeName = string.IsNullOrWhiteSpace(_lastReliableState.ModeName)
                ? "grid-hold"
                : _lastReliableState.ModeName + "-hold";
            return stable;
        }

        private static bool IsReliableListenerState(V2AudioListenerState state)
        {
            if (state.VanillaFallback || state.GridEntityId == 0L)
                return false;

            return state.InsideShip
                || state.SeatedInShip
                || !string.IsNullOrWhiteSpace(state.ContactSource);
        }

        private static bool CanReuseLastReliableState(V2AudioListenerState raw, DateTime now)
        {
            if (_lastReliableUtc == DateTime.MinValue)
                return false;

            if (now - _lastReliableUtc > StableListenerHold)
                return false;

            if (_lastReliableState.GridEntityId == 0L)
                return false;

            if (!raw.VanillaFallback && raw.GridEntityId != 0L)
                return false;

            if (raw.Position == Vector3D.Zero || _lastReliableState.Position == Vector3D.Zero)
                return true;

            // "Still near where I was" must be asked in the last reliable GRID's frame. In world space a ship doing
            // 395 m/s leaves the 10 m hold range in under two frames, so the hold never bridged a brief dropout
            // (a jump, a step off a ledge) on any moving grid.
            Vector3D nowInGrid = ResolveGridLocal(_lastReliableState.GridEntityId, raw.Position);
            return Vector3D.DistanceSquared(nowInGrid, _lastReliableState.GridLocalPosition) <= StableListenerHoldRange * StableListenerHoldRange;
        }

        private static bool HasUsableVanillaRoom(string roomName)
        {
            if (string.IsNullOrWhiteSpace(roomName))
                return false;

            return roomName.IndexOf("unavailable", StringComparison.OrdinalIgnoreCase) < 0
                && roomName.IndexOf("room=?", StringComparison.OrdinalIgnoreCase) < 0;
        }

        private static bool TryGetCharacterGridContact(out long gridEntityId, out string source, out string movementState)
        {
            gridEntityId = 0L;
            source = null;
            movementState = null;

            object controlled = MyAPIGateway.Session?.ControlledObject;
            if (controlled == null)
                return false;

            object entity = TryReadMember(controlled, "Entity") ?? controlled;
            movementState = ReadCharacterMovementState(entity);
            if (!IsPhysicalCharacterContactStateName(movementState))
                return false;

            // The game's own record of the grid under the character's feet (kept by its footstep/ship-sound system).
            // This is the source that actually works on this game version: MyCharacter.m_topGrid below is declared
            // but never assigned in 1.211, and RelativeDampeningEntity is only set if the player picks a dampening
            // target - so walking around inside a ship was reported as "no contact" and dropped to vanilla-fallback.
            try
            {
                MyCubeGrid standingOn = (entity as MyCharacter)?.SoundComp?.StandingOnGrid;
                if (standingOn != null && !standingOn.MarkedForClose && standingOn.EntityId != 0L)
                {
                    gridEntityId = standingOn.EntityId;
                    source = "standing";
                    return true;
                }
            }
            catch
            {
            }

            object topGrid = TryReadMember(entity, "m_topGrid");
            if (TryResolveGridEntityId(topGrid, out gridEntityId))
            {
                source = "topgrid";
                return true;
            }

            object relative = TryReadMember(entity, "RelativeDampeningEntity") ?? TryReadMember(entity, "m_relativeDampeningEntity");
            if (TryResolveGridEntityId(relative, out gridEntityId))
            {
                source = "relative";
                return true;
            }

            return false;
        }

        private static string ReadCharacterMovementState(object entity)
        {
            object state = TryReadMember(entity, "CurrentMovementState") ?? TryInvokeParameterless(entity, "GetWalkingState");
            return state?.ToString();
        }

        private static bool IsPhysicalCharacterContactStateName(string stateName)
        {
            if (string.IsNullOrWhiteSpace(stateName))
                return false;

            switch (stateName.ToLowerInvariant())
            {
                case "flying":
                case "falling":
                case "jump":
                case "died":
                    return false;
                default:
                    return true;
            }
        }

        private static bool TryResolveGridEntityId(object candidate, out long gridEntityId)
        {
            gridEntityId = 0L;
            if (candidate == null)
                return false;

            if (candidate is MyCubeGrid grid)
            {
                gridEntityId = grid.EntityId;
                return gridEntityId != 0L;
            }

            object cubeGrid = TryReadMember(candidate, "CubeGrid");
            gridEntityId = TryReadEntityId(cubeGrid);
            if (gridEntityId != 0L)
                return true;

            object topMostParent = TryInvokeParameterless(candidate, "GetTopMostParent");
            if (topMostParent != null && !ReferenceEquals(topMostParent, candidate))
                return TryResolveGridEntityId(topMostParent, out gridEntityId);

            object parent = TryReadMember(candidate, "Parent");
            if (parent != null && !ReferenceEquals(parent, candidate))
                return TryResolveGridEntityId(parent, out gridEntityId);

            return false;
        }

        private static bool IsCameraNearControlledShip(Vector3D cameraPosition, Vector3D controlledPosition)
        {
            if (cameraPosition == Vector3D.Zero || controlledPosition == Vector3D.Zero)
                return true;

            return Vector3D.DistanceSquared(cameraPosition, controlledPosition) <= SeatInteriorCameraRange * SeatInteriorCameraRange;
        }

        private static bool IsFirstPersonCamera()
        {
            try
            {
                return MyAPIGateway.Session?.CameraController?.IsInFirstPersonView ?? true;
            }
            catch
            {
                return true;
            }
        }

        private static bool TryGetControlledShip(out long gridEntityId, out Vector3D controlledPosition, out Vector3 moveInput, out bool hasMoveInput)
        {
            gridEntityId = 0L;
            controlledPosition = Vector3D.Zero;
            moveInput = Vector3.Zero;
            hasMoveInput = false;

            object controlled = MyAPIGateway.Session?.ControlledObject;
            if (controlled == null)
                return false;

            if (controlled is IMyShipController controller)
            {
                hasMoveInput = TryReadMoveInput(controller, out moveInput);
                gridEntityId = TryReadEntityId(controller.CubeGrid);
                controlledPosition = TryReadPosition(controller);
                return gridEntityId != 0L;
            }

            object grid = TryReadMember(controlled, "CubeGrid")
                ?? TryReadMember(TryReadMember(controlled, "Entity"), "CubeGrid");
            gridEntityId = TryReadEntityId(grid);
            controlledPosition = TryReadPosition(controlled);
            return gridEntityId != 0L;
        }

        private static bool TryReadVector3(object instance, string name, out Vector3 value)
        {
            value = Vector3.Zero;
            object raw = TryReadMember(instance, name);
            if (raw == null)
                return false;

            if (raw is Vector3 vector)
            {
                value = vector;
                return true;
            }

            if (raw is Vector3D vectorD)
            {
                value = new Vector3((float)vectorD.X, (float)vectorD.Y, (float)vectorD.Z);
                return true;
            }

            return false;
        }

        private static bool TryReadMoveInput(object controlled, out Vector3 moveInput)
        {
            moveInput = Vector3.Zero;

            try
            {
                if (controlled is Sandbox.ModAPI.Ingame.IMyShipController controller)
                {
                    moveInput = controller.MoveIndicator;
                    return true;
                }
            }
            catch
            {
            }

            return TryReadVector3(controlled, "MoveIndicator", out moveInput);
        }

        private static object TryReadMember(object instance, string name)
        {
            if (instance == null)
                return null;

            try
            {
                PropertyInfo property = instance.GetType().GetProperty(name, InstanceMembers);
                if (property != null)
                    return property.GetValue(instance, null);

                FieldInfo field = instance.GetType().GetField(name, InstanceMembers);
                return field?.GetValue(instance);
            }
            catch
            {
                return null;
            }
        }

        private static object TryInvokeParameterless(object instance, string name)
        {
            if (instance == null)
                return null;

            try
            {
                MethodInfo method = instance.GetType().GetMethod(name, InstanceMembers, null, Type.EmptyTypes, null);
                return method?.Invoke(instance, null);
            }
            catch
            {
                return null;
            }
        }

        private static long TryReadEntityId(object instance)
        {
            if (instance == null)
                return 0L;

            try
            {
                object value = TryReadMember(instance, "EntityId");
                if (value == null)
                    return 0L;

                return Convert.ToInt64(value);
            }
            catch
            {
                return 0L;
            }
        }

        private static Vector3D TryReadPosition(object instance)
        {
            if (instance == null)
                return Vector3D.Zero;

            try
            {
                MethodInfo method = instance.GetType().GetMethod("GetPosition", InstanceMembers, null, Type.EmptyTypes, null);
                object result = method?.Invoke(instance, null);
                if (result is Vector3D directPosition)
                    return directPosition;
            }
            catch
            {
            }

            try
            {
                object worldMatrix = TryReadMember(instance, "WorldMatrix");
                if (worldMatrix is MatrixD matrix)
                    return matrix.Translation;
            }
            catch
            {
            }

            object entity = TryReadMember(instance, "Entity");
            if (entity != null && !ReferenceEquals(entity, instance))
                return TryReadPosition(entity);

            return Vector3D.Zero;
        }
    }
}
