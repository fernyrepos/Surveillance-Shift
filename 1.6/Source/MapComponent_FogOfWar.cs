using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace SurveillanceShift
{
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
    public class HotSwappableAttribute : Attribute
    {
    }

    [StaticConstructorOnStartup]
    [HotSwappable]
    public class MapComponent_FogOfWar : MapComponent
    {
        private const int UpdateIntervalTicks = 12;
        private const int SectionSize = 16;
        private const int WalkieTalkieSightingRadiusSq = 676;
        private const float ArrowEdgeDistance = 7f;
        private const float ArrowCenterRadiusSq = 9f * 9f;
        private const int ArrowRenderQueue = 4400;
        private static readonly float FogAltitude = AltitudeLayer.Weather.AltitudeFor() + 0.05f;

        private static readonly Material DarkFogMat = MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Transparent, new ColorInt(25, 25, 25).ToColor, 3900);
        private static readonly float ArrowAltitude = AltitudeLayer.Weather.AltitudeFor() + 0.1f;
        private static readonly Material HostileArrowMat = MaterialPool.MatFrom("UI/Overlays/Arrow", ShaderDatabase.Transparent, DefsOf.SS_Mote_PingHostile.graphicData.color, ArrowRenderQueue);
        private static readonly Material FriendlyArrowMat = MaterialPool.MatFrom("UI/Overlays/Arrow", ShaderDatabase.Transparent, DefsOf.SS_Mote_PingFriendly.graphicData.color, ArrowRenderQueue);

        private bool[] visibleCells;
        private bool[] viewCells;
        private bool[] prevViewCells;
        private bool lastMerged;
        private bool[] prevCells;
        private bool[] discovered;
        private readonly Dictionary<int, Mesh> sectionMeshes = new();
        private readonly List<Vector3> sectionVertices = new(SectionSize * SectionSize * 4);
        private readonly List<Vector2> sectionUVs = new(SectionSize * SectionSize * 4);
        private readonly List<int> sectionIndices = new(SectionSize * SectionSize * 6);
        private int sectionsX;
        private int sectionsZ;
        private bool firstPass = true;
        private List<MutedArrival> mutedArrivals = new();
        private List<Message> mutedMessages = new();
        private List<Letter> mutedLetters = new();
        private HashSet<int> sightedHostileIDs = new();
        private int lastSignalHornTick = -2500;
        private const int SignalHornMapCooldownTicks = 2500;
        private SoftFogRenderer softFog;
        private bool lastSoftFogEnabled = SoftFogRenderer.Enabled;
        private bool showingWholeMap;

        private SoftFogRenderer SoftFog => softFog ??= new SoftFogRenderer(map);

        public class MutedArrival : IExposable
        {
            public Letter letter;
            public List<Pawn> pawns = new();
            public bool isHostile;

            public void ExposeData()
            {
                Scribe_Deep.Look(ref letter, "letter");
                Scribe_Collections.Look(ref pawns, "pawns", LookMode.Reference);
                Scribe_Values.Look(ref isHostile, "isHostile");
            }
        }

        public MapComponent_FogOfWar(Map map) : base(map)
        {
            visibleCells = new bool[map.cellIndices.NumGridCells];
            prevCells = new bool[map.cellIndices.NumGridCells];
            discovered = new bool[map.cellIndices.NumGridCells];
        }

        public bool IsVisible(IntVec3 cell)
        {
            if ((uint)cell.x >= (uint)map.Size.x || (uint)cell.z >= (uint)map.Size.z) return false;
            return visibleCells[cell.z * map.Size.x + cell.x];
        }

        public void QueueArrival(Letter letter, List<Pawn> pawns, bool isHostile)
        {
            mutedArrivals.Add(new MutedArrival
            {
                letter = letter,
                pawns = pawns,
                isHostile = isHostile
            });
        }

        public void QueueMessage(Message message)
        {
            mutedMessages.Add(message);
        }

        public void QueueLetter(Letter letter)
        {
            mutedLetters.Add(letter);
        }

        public override void FinalizeInit()
        {
            base.FinalizeInit();
            State.PlayStartRealtime = Time.realtimeSinceStartup;
            if (State.IsLimitedAwareness)
            {
                LongEventHandler.ExecuteWhenFinished(() => RecalculateVisibility());
            }
        }

        public override void MapComponentTick()
        {
            if (State.IsLimitedAwareness && Find.TickManager.TicksGame % UpdateIntervalTicks == 0)
            {
                RecalculateVisibility();
                ProcessMutedArrivals();
                ProcessMutedMessages();
                ProcessMutedLetters();
                if (State.AlertsActive)
                {
                    ProcessWalkieTalkieSightings();
                    ProcessMechSightings();
                    ProcessSignalHornSightings();
                }
            }
        }

        public override void MapComponentUpdate()
        {
            WalkieView.Update();
            Pawn_DrawGUIOverlay_Patch.RenderQueued();
            if (showingWholeMap && State.IsLimitedAwareness && AnyViewers())
            {
                RecalculateVisibility();
            }
            if (State.IsLimitedAwareness is false || Find.CurrentMap != map || WorldRendererUtility.WorldSelected) return;
            if (WorldComponent_GravshipController.CutsceneInProgress || WorldComponent_GravshipController.GravshipRenderInProgess) return;

            RefreshScopeOverlay();

            if (SoftFogRenderer.Enabled)
            {
                SoftFog.Draw();
            }
            else
            {
                var viewRect = Find.CameraDriver.CurrentViewRect;
                var minSX = Mathf.Max(0, viewRect.minX / SectionSize);
                var maxSX = Mathf.Min(sectionsX - 1, viewRect.maxX / SectionSize);
                var minSZ = Mathf.Max(0, viewRect.minZ / SectionSize);
                var maxSZ = Mathf.Min(sectionsZ - 1, viewRect.maxZ / SectionSize);

                for (var sz = minSZ; sz <= maxSZ; sz++)
                {
                    var row = sz * sectionsX;
                    for (var sx = minSX; sx <= maxSX; sx++)
                    {
                        if (sectionMeshes.TryGetValue(row + sx, out var mesh))
                        {
                            Graphics.DrawMesh(mesh, Vector3.zero, Quaternion.identity, DarkFogMat, SoftFogRenderer.DrawLayer);
                        }
                    }
                }
            }

            DrawPingArrows();
        }

        private void DrawPingArrows()
        {
            DrawPings(DefsOf.SS_Mote_PingHostile, HostileArrowMat);
            DrawPings(DefsOf.SS_Mote_PingFriendly, FriendlyArrowMat);
        }

        private void DrawPings(ThingDef def, Material mat)
        {
            foreach (var thing in map.listerThings.ThingsOfDef(def))
            {
                DrawPingArrow(((Mote)thing).exactPosition, mat);
            }
        }

        private static Vector3 PingArrowPosition(Vector3 mapTarget, out Quaternion rotation)
        {
            var center = UI.UIToMapPosition(UI.screenWidth / 2, UI.screenHeight / 2);
            Vector3 position;
            if ((center - mapTarget).MagnitudeHorizontalSquared() < ArrowCenterRadiusSq)
            {
                position = mapTarget;
                position.z -= 1.5f;
                rotation = Quaternion.identity;
            }
            else
            {
                var dir = (mapTarget - center).Yto0().normalized;
                position = center + dir * ArrowEdgeDistance;
                rotation = Quaternion.LookRotation(dir);
            }
            position.y = ArrowAltitude;
            return position;
        }

        private void DrawPingArrow(Vector3 mapTarget, Material mat)
        {
            var position = PingArrowPosition(mapTarget, out var rotation);
            Graphics.DrawMesh(MeshPool.plane20, Matrix4x4.TRS(position, rotation, new Vector3(0.7f, 1f, 0.7f)), mat, 0);
        }

        public override void MapComponentOnGUI()
        {
            base.MapComponentOnGUI();
            if (State.IsLimitedAwareness is false || Find.CurrentMap != map || Find.WindowStack.WindowsPreventCameraMotion) return;
            DoPingCloseButtons(DefsOf.SS_Mote_PingHostile);
            DoPingCloseButtons(DefsOf.SS_Mote_PingFriendly);
        }

        private void DoPingCloseButtons(ThingDef def)
        {
            var motes = map.listerThings.ThingsOfDef(def);
            for (var i = motes.Count - 1; i >= 0; i--)
            {
                var mote = (Mote)motes[i];
                var position = PingArrowPosition(mote.exactPosition, out _);
                var screen = position.MapToUIPosition();
                var cellPixels = (position + new Vector3(1f, 0f, 0f)).MapToUIPosition().x - screen.x;
                var half = Mathf.Max(18f, cellPixels * 0.9f);
                var hitRect = new Rect(screen.x - half, screen.y - half, half * 2f, half * 2f);
                if (Mouse.IsOver(hitRect) is false) continue;

                var size = Mathf.Clamp(cellPixels * 0.6f, 18f, 28f);
                var closeRect = new Rect(hitRect.xMax - size, hitRect.y - size * 0.25f, size, size);
                if (Widgets.ButtonImage(closeRect, TexButton.CloseXSmall))
                {
                    mote.Destroy();
                    Event.current.Use();
                }
                TooltipHandler.TipRegion(closeRect, "SS_PingDismiss".Translate());
            }
        }

        private bool AnyViewers()
        {
            return map.mapPawns.FreeColonistsSpawned.Any() || AnyCrewedVehicle();
        }

        private bool AnyCrewedVehicle()
        {
            if (ModCompatibility.VehicleFrameworkAvailable is false) return false;
            foreach (var pawn in map.mapPawns.AllPawnsSpawned)
            {
                if (ModCompatibility.VehicleSightRadius(pawn) > 0) return true;
            }
            return false;
        }

        public void RecalculateVisibility(bool gravshipReveal = false, HashSet<IntVec3> excludeCells = null)
        {
            var count = map.cellIndices.NumGridCells;
            if (visibleCells.Length != count)
            {
                visibleCells = new bool[count];
                prevCells = new bool[count];
                firstPass = true;
            }
            showingWholeMap = AnyViewers() is false;
            if (showingWholeMap)
            {
                (visibleCells, prevCells) = (prevCells, visibleCells);
                for (var i = 0; i < count; i++)
                {
                    visibleCells[i] = true;
                }
                ApplyFog();
                return;
            }
            if (gravshipReveal || Find.GravshipController.LandingAreaConfirmationInProgress || WorldComponent_GravshipController.CutsceneInProgress || Find.CurrentGravship != null)
            {
                (visibleCells, prevCells) = (prevCells, visibleCells);
                for (var i = 0; i < count; i++)
                {
                    visibleCells[i] = map.roofGrid.Roofed(i) is false;
                }
                if (excludeCells != null)
                {
                    foreach (var cell in excludeCells)
                    {
                        visibleCells[map.cellIndices.CellToIndex(cell)] = true;
                    }
                }
                ApplyFog();
            }
            else
            {
                (visibleCells, prevCells) = (prevCells, visibleCells);
                Array.Clear(visibleCells, 0, count);
                if (ModCompatibility.IsPerspectiveShiftAuthentic())
                {
                    var avatar = ModCompatibility.GetPerspectiveShiftAvatar();
                    if (avatar != null && avatar.Spawned && avatar.Map == map && avatar.Dead is false)
                    {
                        var radius = avatar.SightRadius();
                        ShadowCaster.ComputeFieldOfView(avatar.Position, radius, map, visibleCells);
                        if (ModCompatibility.TryGetAvatarLeanCell(avatar, out var leanCell))
                        {
                            ShadowCaster.ComputeFieldOfView(leanCell, radius, map, visibleCells);
                        }
                    }
                    WalkieView.ApplyFieldOfView(map, visibleCells);
                    foreach (var b in map.listerBuildings.allBuildingsColonist)
                    {
                        if (b is Building_Camera cam)
                        {
                            if (cam.IsActive && (ModCompatibility.IsPerspectiveShiftCameraLockedTo(cam.Position) || State.ActiveFeedCamera == cam))
                            {
                                cam.ComputeCameraFOV(visibleCells);
                            }
                        }
                        else if (b is Building_Watchtower tower && tower.IsMannedByAvatar)
                        {
                            tower.ComputeWatchtowerFOV(visibleCells);
                        }
                    }
                }
                else
                {
                    foreach (var pawn in map.mapPawns.FreeColonistsSpawned)
                    {
                        if (pawn.Dead is false)
                        {
                            var radius = pawn.SightRadius();
                            ShadowCaster.ComputeFieldOfView(pawn.Position, radius, map, visibleCells);
                            if (ModCompatibility.TryGetAvatarLeanCell(pawn, out var leanCell))
                            {
                                ShadowCaster.ComputeFieldOfView(leanCell, radius, map, visibleCells);
                            }
                        }
                    }
                    if (ModCompatibility.VehicleFrameworkAvailable)
                    {
                        foreach (var spawned in map.mapPawns.AllPawnsSpawned)
                        {
                            var vehicleRadius = ModCompatibility.VehicleSightRadius(spawned);
                            if (vehicleRadius > 0)
                            {
                                ShadowCaster.ComputeFieldOfView(spawned.Position, vehicleRadius, map, visibleCells);
                            }
                        }
                    }
                    foreach (var b in map.listerBuildings.allBuildingsColonist)
                    {
                        if (b is Building_Camera cam)
                        {
                            cam.ComputeCameraFOV(visibleCells);
                        }
                        else if (b is Building_Watchtower tower)
                        {
                            tower.ComputeWatchtowerFOV(visibleCells);
                        }
                    }
                }

                ApplyCompanionVision();

                ScopeView.ApplyFieldOfView(map, visibleCells);

                ApplyFog();
            }
        }

        private void ApplyCompanionVision()
        {
            var settings = SurveillanceShiftMod.settings;
            if (settings.animalsUnfog is false && settings.mechsUnfog is false) return;
            foreach (var pawn in map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer))
            {
                if (pawn.RaceProps.Humanlike || pawn.Dead || pawn.CompanionUnfogs() is false) continue;
                ShadowCaster.ComputeFieldOfView(pawn.Position, pawn.SightRadius(), map, visibleCells);
            }
        }

        public void RefreshScopeOverlay()
        {
            if (ScopeView.ScopeMoved(map) is false) return;
            if (visibleCells.Length != map.cellIndices.NumGridCells) return;
            ScopeView.ApplyFieldOfView(map, visibleCells);
            firstPass = true;
            ApplyFog();
        }

        private void ApplyFog()
        {
            if (SoftFogRenderer.Enabled != lastSoftFogEnabled)
            {
                lastSoftFogEnabled = SoftFogRenderer.Enabled;
                firstPass = true;
                if (SoftFogRenderer.Enabled)
                {
                    ClearSectionMeshes();
                }
            }
            var current = visibleCells;
            var previous = prevCells;
            (viewCells, prevViewCells) = (prevViewCells, viewCells);
            var merged = ModCompatibility.MergeLowerLevelVision(map, visibleCells, ref viewCells);
            if (merged)
            {
                if (prevViewCells == null || prevViewCells.Length != viewCells.Length)
                {
                    prevViewCells = new bool[viewCells.Length];
                    firstPass = true;
                }
                current = viewCells;
                previous = prevViewCells;
            }
            if (merged != lastMerged)
            {
                lastMerged = merged;
                firstPass = true;
            }
            if (SoftFogRenderer.Enabled)
            {
                if (showingWholeMap is false)
                {
                    for (var i = 0; i < current.Length; i++)
                    {
                        if (current[i])
                        {
                            discovered[i] = true;
                        }
                    }
                    ModCompatibility.ShareDiscoveredWithUpperLevels(map, discovered);
                }
                SoftFog.Submit(current, discovered, merged ? visibleCells : null);
            }
            else
            {
                RebuildSections(current, previous);
            }
        }

        private void ClearSectionMeshes()
        {
            foreach (var mesh in sectionMeshes.Values)
            {
                UnityEngine.Object.Destroy(mesh);
            }
            sectionMeshes.Clear();
        }

        private void RebuildSections(bool[] visibleCells, bool[] prevCells)
        {
            sectionsX = (map.Size.x + SectionSize - 1) / SectionSize;
            sectionsZ = (map.Size.z + SectionSize - 1) / SectionSize;
            var mapX = map.Size.x;
            var mapZ = map.Size.z;

            for (var sz = 0; sz < sectionsZ; sz++)
            {
                var z0 = sz * SectionSize;
                var zMax = Mathf.Min(z0 + SectionSize, mapZ);
                var zSpan = zMax - z0;

                for (var sx = 0; sx < sectionsX; sx++)
                {
                    var x0 = sx * SectionSize;
                    var xMax = Mathf.Min(x0 + SectionSize, mapX);
                    var totalCells = (xMax - x0) * zSpan;

                    var changed = firstPass;
                    var foggedCount = 0;

                    for (var z = z0; z < zMax; z++)
                    {
                        var row = z * mapX;
                        for (var x = x0; x < xMax; x++)
                        {
                            var idx = row + x;
                            if (visibleCells[idx] is false)
                            {
                                foggedCount++;
                            }
                            if (changed is false && visibleCells[idx] != prevCells[idx])
                            {
                                changed = true;
                            }
                        }
                    }

                    if (changed is false) continue;

                    var key = sz * sectionsX + sx;

                    if (foggedCount == 0)
                    {
                        if (sectionMeshes.Remove(key, out var cleared))
                        {
                            UnityEngine.Object.Destroy(cleared);
                        }
                        continue;
                    }

                    sectionVertices.Clear();
                    sectionUVs.Clear();
                    sectionIndices.Clear();

                    if (foggedCount == totalCells)
                    {
                        AddQuad(x0, z0, xMax, zMax);
                    }
                    else
                    {
                        for (var z = z0; z < zMax; z++)
                        {
                            var row = z * mapX;
                            for (var x = x0; x < xMax; x++)
                            {
                                if (visibleCells[row + x] is false)
                                {
                                    AddQuad(x, z, x + 1, z + 1);
                                }
                            }
                        }
                    }

                    if (sectionMeshes.TryGetValue(key, out var mesh) is false)
                    {
                        mesh = new Mesh
                        {
                            name = "SSFog_" + sx + "_" + sz
                        };
                        sectionMeshes[key] = mesh;
                    }
                    mesh.Clear();
                    mesh.SetVertices(sectionVertices);
                    mesh.SetUVs(0, sectionUVs);
                    mesh.SetIndices(sectionIndices, MeshTopology.Triangles, 0);
                }
            }

            firstPass = false;
        }

        private void AddQuad(float x1, float z1, float x2, float z2)
        {
            var v = sectionVertices.Count;
            sectionVertices.Add(new Vector3(x1, FogAltitude, z1));
            sectionVertices.Add(new Vector3(x1, FogAltitude, z2));
            sectionVertices.Add(new Vector3(x2, FogAltitude, z2));
            sectionVertices.Add(new Vector3(x2, FogAltitude, z1));
            sectionUVs.Add(new Vector2(0f, 0f));
            sectionUVs.Add(new Vector2(0f, 1f));
            sectionUVs.Add(new Vector2(1f, 1f));
            sectionUVs.Add(new Vector2(1f, 0f));
            sectionIndices.Add(v);
            sectionIndices.Add(v + 1);
            sectionIndices.Add(v + 2);
            sectionIndices.Add(v);
            sectionIndices.Add(v + 2);
            sectionIndices.Add(v + 3);
        }

        private void ProcessMutedArrivals()
        {
            for (int i = mutedArrivals.Count - 1; i >= 0; i--)
            {
                var arrival = mutedArrivals[i];
                arrival.pawns.RemoveAll(p => p.Dead || p.Discarded || p.Spawned && p.Map != map);

                if (arrival.pawns.Count == 0)
                {
                    mutedArrivals.RemoveAt(i);
                    continue;
                }

                foreach (var pawn in arrival.pawns)
                {
                    if (pawn.Spawned && pawn.Position.InBounds(map) && visibleCells[map.cellIndices.CellToIndex(pawn.Position)])
                    {
                        arrival.letter.lookTargets = new LookTargets(pawn);
                        Find.LetterStack.ReceiveLetter(arrival.letter);
                        Building_Loudspeaker.BroadcastNews(map, arrival.isHostile);
                        mutedArrivals.RemoveAt(i);
                        break;
                    }
                }
            }
        }

        private void ProcessMechSightings()
        {
            foreach (var pawn in map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer))
            {
                if (pawn.Dead || pawn.Downed || pawn.IsLinkedMech() is false) continue;
                State.CheckMechThreat(pawn);
            }
        }

        private void ProcessWalkieTalkieSightings()
        {
            var avatar = ModCompatibility.GetPerspectiveShiftAvatar();
            if (ModCompatibility.IsPerspectiveShiftAuthentic() && avatar != null && WalkieView.HasWalkie(avatar) is false)
            {
                return;
            }

            var spotters = new List<Pawn>();
            foreach (var colonist in map.mapPawns.FreeColonistsSpawned)
            {
                if (colonist.Dead is false && colonist != avatar && WalkieView.HasWalkie(colonist))
                {
                    spotters.Add(colonist);
                }
            }
            if (spotters.Count == 0) return;
            var newSightings = new List<(Pawn hostile, Pawn spotter)>();
            var anySighting = false;
            foreach (var hostile in map.mapPawns.AllPawnsSpawned)
            {
                if (hostile.HostileTo(Faction.OfPlayer) is false || hostile.Dead || hostile.IsPsychologicallyInvisible() || sightedHostileIDs.Contains(hostile.thingIDNumber)) continue;
                foreach (var spotter in spotters)
                {
                    if (spotter.Position.DistanceToSquared(hostile.Position) > WalkieTalkieSightingRadiusSq || GenSight.LineOfSight(spotter.Position, hostile.Position, map) is false) continue;
                    sightedHostileIDs.Add(hostile.thingIDNumber);
                    anySighting = true;
                    State.SpawnPing(hostile.Position, map, true);
                    if (TryReportIncidentArrival(hostile) is false && LetterStackHasTarget(hostile) is false)
                    {
                        newSightings.Add((hostile, spotter));
                    }
                    break;
                }
            }
            if (anySighting is false) return;
            Building_Loudspeaker.BroadcastNews(map, true);
            if (newSightings.Count == 0) return;
            var text = string.Join("\n", newSightings.Select(s => "SS_HostileSpottedDesc".Translate(s.spotter.LabelShort, s.hostile.LabelShort)));
            State.ReceiveLetterUnmuted(LetterMaker.MakeLetter("SS_HostileSpotted".Translate(), text, LetterDefOf.ThreatBig, new LookTargets(newSightings.Select(s => s.hostile))));
        }

        private const int ThreatGroupWindowTicks = 1800;
        private const float ThreatGroupRadius = 15f;
        private readonly List<(int tick, IntVec3 pos)> recentThreatReports = new();

        public bool ShouldSuppressThreatLetter(Thing hostile)
        {
            if (SurveillanceShiftMod.settings.groupThreatReports is false) return false;
            var now = Find.TickManager.TicksGame;
            recentThreatReports.RemoveAll(r => now - r.tick > ThreatGroupWindowTicks);
            if (hostile is Pawn p && LetterStackHasTarget(p)) return true;
            for (var i = 0; i < recentThreatReports.Count; i++)
            {
                if (recentThreatReports[i].pos.InHorDistOf(hostile.Position, ThreatGroupRadius) is false) continue;
                recentThreatReports[i] = (now, hostile.Position);
                return true;
            }
            recentThreatReports.Add((now, hostile.Position));
            return false;
        }

        public bool TryReportIncidentArrival(Pawn hostile)
        {
            for (int i = mutedArrivals.Count - 1; i >= 0; i--)
            {
                var arrival = mutedArrivals[i];
                if (arrival.pawns.Contains(hostile) is false) continue;
                foreach (var pawn in arrival.pawns)
                {
                    sightedHostileIDs.Add(pawn.thingIDNumber);
                }
                arrival.letter.lookTargets = new LookTargets(hostile);
                State.ReceiveLetterUnmuted(arrival.letter);
                mutedArrivals.RemoveAt(i);
                return true;
            }
            return false;
        }

        private bool LetterStackHasTarget(Pawn pawn)
        {
            foreach (var letter in Find.LetterStack.LettersListForReading)
            {
                var targets = letter.lookTargets?.targets;
                if (targets.NullOrEmpty()) continue;
                foreach (var t in targets)
                {
                    if (t.Thing == pawn) return true;
                }
            }
            return false;
        }

        private void ProcessSignalHornSightings()
        {
            if (Find.TickManager.TicksGame < lastSignalHornTick + SignalHornMapCooldownTicks) return;
            var avatar = ModCompatibility.GetPerspectiveShiftAvatar();
            var hornBearers = new List<(Pawn pawn, CompSignalHorn horn)>();
            foreach (var colonist in map.mapPawns.FreeColonistsSpawned)
            {
                if (colonist.Dead || colonist.Downed || colonist.InMentalState || colonist.Awake() is false || colonist == avatar) continue;
                var horn = CompSignalHorn.FindSignalHorn(colonist);
                if (horn != null && horn.CanBlowNow)
                {
                    hornBearers.Add((colonist, horn));
                }
            }
            if (hornBearers.Count == 0) return;

            foreach (var hostile in map.mapPawns.AllPawnsSpawned)
            {
                if (hostile.Dead || hostile.Downed || hostile.IsPsychologicallyInvisible() || hostile.HostileTo(Faction.OfPlayer) is false || sightedHostileIDs.Contains(hostile.thingIDNumber)) continue;

                foreach (var (spotter, horn) in hornBearers)
                {
                    var tower = spotter.CurJobDef == DefsOf.SS_ManWatchtower && spotter.jobs.curDriver is JobDriver_ManWatchtower driver && driver.IsAtTop ? spotter.CurJob.targetA.Thing as Building_Watchtower : null;
                    var sightRadius = tower != null ? FogStyle.ScaleRadius(tower.Extension.sightRadius) : spotter.SightRadius();
                    var canSee = tower != null
                        ? tower.CanWatchtowerSee(hostile.Position)
                        : spotter.Position.DistanceToSquared(hostile.Position) <= sightRadius * sightRadius && GenSight.LineOfSight(spotter.Position, hostile.Position, map, skipFirstCell: true);
                    if (canSee)
                    {
                        sightedHostileIDs.Add(hostile.thingIDNumber);
                        horn.Blow(spotter);
                        lastSignalHornTick = Find.TickManager.TicksGame;
                        foreach (var h in map.mapPawns.AllPawnsSpawned)
                        {
                            if (h.HostileTo(Faction.OfPlayer) && h.IsPsychologicallyInvisible() is false && (map.IsVisible(h.Position) || spotter.Position.DistanceToSquared(h.Position) <= sightRadius * sightRadius))
                            {
                                sightedHostileIDs.Add(h.thingIDNumber);
                            }
                        }
                        return;
                    }
                }
            }
        }

        private void ProcessMutedLetters()
        {
            for (int i = mutedLetters.Count - 1; i >= 0; i--)
            {
                var letter = mutedLetters[i];
                if (HasCheckableTarget(letter.lookTargets) is false)
                {
                    mutedLetters.RemoveAt(i);
                }
                else if (AnyTargetVisible(letter.lookTargets))
                {
                    letter.lookTargets = new LookTargets(letter.lookTargets.targets.Where(t => t.IsValid).ToArray());
                    mutedLetters.RemoveAt(i);
                    Find.LetterStack.ReceiveLetter(letter);
                }
            }
        }

        private void ProcessMutedMessages()
        {
            for (int i = mutedMessages.Count - 1; i >= 0; i--)
            {
                var message = mutedMessages[i];
                if (HasCheckableTarget(message.lookTargets) is false)
                {
                    mutedMessages.RemoveAt(i);
                }
                else if (AnyTargetVisible(message.lookTargets))
                {
                    message.ResetTimer();
                    mutedMessages.RemoveAt(i);
                    Messages.Message(message);
                }
            }
        }

        private bool HasCheckableTarget(LookTargets lookTargets)
        {
            return lookTargets.targets.Any(t => t.ThingDestroyed is false);
        }

        private bool AnyTargetVisible(LookTargets lookTargets)
        {
            return lookTargets.targets.Any(t => t.ThingDestroyed is false && t.Map == map && t.Cell.InBounds(map) && visibleCells[map.cellIndices.CellToIndex(t.Cell)]);
        }

        public override void MapRemoved()
        {
            base.MapRemoved();
            softFog?.Dispose();
            softFog = null;
            ClearSectionMeshes();
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Collections.Look(ref mutedArrivals, "SS_MutedArrivals", LookMode.Deep);
            Scribe_Collections.Look(ref mutedMessages, "SS_MutedMessages", LookMode.Deep);
            Scribe_Collections.Look(ref mutedLetters, "SS_MutedLetters", LookMode.Deep);
            Scribe_Collections.Look(ref sightedHostileIDs, "SS_SightedHostileIDs", LookMode.Value);
            Scribe_Values.Look(ref lastSignalHornTick, "SS_lastSignalHornTick", -SignalHornMapCooldownTicks);
            DataExposeUtility.LookBoolArray(ref discovered, map.cellIndices.NumGridCells, "SS_DiscoveredCells");
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                mutedArrivals ??= new List<MutedArrival>();
                mutedMessages ??= new List<Message>();
                mutedLetters ??= new List<Letter>();
                sightedHostileIDs ??= new HashSet<int>();
                if (discovered == null || discovered.Length != map.cellIndices.NumGridCells)
                {
                    discovered = new bool[map.cellIndices.NumGridCells];
                }
            }
        }
    }
}
