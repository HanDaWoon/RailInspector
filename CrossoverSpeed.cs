using System.Collections.Generic;
using System.Globalization;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game.Common;
using Game.Net;
using PathNode = Game.Pathfind.PathNode;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using TrackLane = Game.Net.TrackLane;
using SubLane = Game.Net.SubLane;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        struct MainLine
        {
            public Entity lane;
            public PathNode far;
            public float3 start, end;
            public float bend;
        }

        struct SwitchPort
        {
            public Entity turn;
            public PathNode joint;
            public MainLine main;
        }

        EntityQuery switchLanes;
        readonly Dictionary<Entity, float> crossoverChanges = new Dictionary<Entity, float>();
        readonly Dictionary<Entity, TrackTypes> crossoverRailTypes = new Dictionary<Entity, TrackTypes>();
        ValueBinding<bool> crossoverOption;
        ValueBinding<int> crossoverCount;
        bool crossoverEnabled = true;
        float nextCrossoverCheck;
        int lastMatched = -1, lastAdjusted = -1;

        void SetupCrossovers()
        {
            switchLanes = GetEntityQuery(new EntityQueryDesc {
                All = new[] { ComponentType.ReadOnly<TrackLane>(), ComponentType.ReadOnly<NodeLane>(),
                    ComponentType.ReadOnly<LaneOverlap>(), ComponentType.ReadOnly<Lane>(), ComponentType.ReadOnly<Curve>(),
                    ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Owner>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() }
            });
            AddBinding(crossoverOption = new ValueBinding<bool>(Group, "crossoverEnabled", true));
            AddBinding(crossoverCount = new ValueBinding<int>(Group, "crossoverCount", 0));
            SetupCrossoverMap();
            AddBinding(new TriggerBinding<bool>(Group, "setCrossoverEnabled", enabled => {
                crossoverEnabled = enabled;
                crossoverOption.Update(enabled);
                if (!enabled) ShowCrossoverMap("");
                nextCrossoverCheck = 0;
                TickCrossovers();
                requested = true;
            }));
        }

        void ResetCrossovers()
        {
            ShowCrossoverMap("");
            crossoverEnabled = true;
            nextCrossoverCheck = 0;
            crossoverChanges.Clear();
            crossoverRailTypes.Clear();
            lastMatched = lastAdjusted = -1;
            crossoverOption?.Update(true);
            crossoverCount?.Update(0);
        }

        float NativeCrossoverBend(Entity lane)
        {
            if (!Live<PrefabRef>(lane) || !Live<Curve>(lane)) return float.NaN;
            var prefab = EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab;
            if (!Live<NetLaneData>(prefab) || !Live<TrackLaneData>(prefab)) return float.NaN;
            var curve = EntityManager.GetComponentData<Curve>(lane);
            float width = EntityManager.GetComponentData<NetLaneData>(prefab).m_Width;
            float result = NetUtils.CalculateCurviness(curve, width);
            if (result > 0.000001f && Live<NodeLane>(lane))
                result = math.min(result, EntityManager.GetComponentData<TrackLaneData>(prefab).m_MaxCurviness);
            return result;
        }

        float OriginalCrossoverBend(Entity lane, float current)
        {
            return crossoverChanges.TryGetValue(lane, out float applied) && current == applied
                ? NativeCrossoverBend(lane) : current;
        }

        TrackTypes PublicRailTypes(Entity lane)
        {
            if (!crossoverRailTypes.TryGetValue(lane, out var types))
                crossoverRailTypes.Add(lane, types = ReadPublicRailTypes(lane));
            return types;
        }

        TrackTypes ReadPublicRailTypes(Entity lane)
        {
            if (!Live<TrackLane>(lane) || !Live<Lane>(lane) || !Live<Curve>(lane) || !Live<PrefabRef>(lane) ||
                IsBuildingTrack(lane)) return TrackTypes.None;
            var track = EntityManager.GetComponentData<TrackLane>(lane);
            if ((track.m_Flags & (TrackLaneFlags.Station | TrackLaneFlags.LevelCrossing)) != 0) return TrackTypes.None;
            var prefab = EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab;
            return Live<TrackLaneData>(prefab) ? EntityManager.GetComponentData<TrackLaneData>(prefab).m_TrackTypes : TrackTypes.None;
        }

        // A turnout contains more than one travel movement. The alternative must
        // actually share a path endpoint and follow a through track past the frog.
        bool TryMainLine(Entity lane, PathNode joint, out MainLine line)
        {
            line = default;
            var path = EntityManager.GetComponentData<Lane>(lane);
            bool start = path.m_StartNode.Equals(joint), end = path.m_EndNode.Equals(joint);
            if (start == end) return false;
            var c = EntityManager.GetComponentData<Curve>(lane).m_Bezier;
            var axis = math.normalizesafe(c.d.xz - c.a.xz);
            var entry = Geometry.EndpointDirection(c.a, c.b, c.c, c.d);
            var exit = Geometry.EndpointDirection(c.d, c.c, c.b, c.a);
            if (math.dot(axis, math.normalizesafe(entry.xz)) < 0.94f ||
                math.dot(axis, -math.normalizesafe(exit.xz)) < 0.94f) return false;
            line = new MainLine { lane = lane, far = start ? path.m_EndNode : path.m_StartNode,
                start = start ? c.a : c.d, end = start ? c.d : c.a,
                bend = EntityManager.GetComponentData<TrackLane>(lane).m_Curviness };
            line.bend = OriginalCrossoverBend(lane, line.bend);
            return math.isfinite(line.bend) && line.bend >= 0;
        }

        internal static bool ParallelTracks(float2 a, float2 b, float2 c, float2 d)
        {
            // a→b and c→d are the two straight-through alternatives. The diagonal
            // is a→d. Both lateral offsets must point to the same adjacent track.
            var first = math.normalizesafe(b - a);
            var second = math.normalizesafe(d - c);
            if (math.dot(first, second) < 0.966f) return false;
            var forward = math.normalizesafe(first + second);
            var side = new float2(-forward.y, forward.x);
            float left = math.dot(c - a, side), right = math.dot(d - b, side);
            float min = math.min(math.abs(left), math.abs(right)), max = math.max(math.abs(left), math.abs(right));
            return min >= 1.25f && max <= 20f && min >= 0.5f * max && left * right > 0f &&
                math.dot(d - a, forward) > 0f;
        }

        static void AddBend(Dictionary<Entity, float> targets, Entity lane, float bend)
        {
            // At a shared movement choose the more restrictive of the main lines.
            if (!targets.TryGetValue(lane, out float previous) || bend > previous) targets[lane] = bend;
        }

        Entity EdgeLaneAt(Entity node, PathNode joint, TrackTypes types)
        {
            int index = joint.GetOwnerIndex();
            if (!EntityManager.HasBuffer<ConnectedEdge>(node)) return Entity.Null;
            foreach (var connected in EntityManager.GetBuffer<ConnectedEdge>(node, true))
            {
                Entity edge = connected.m_Edge;
                if (edge.Index != index || !Live<Edge>(edge) || IsBuildingOwned(edge) ||
                    !EntityManager.HasBuffer<SubLane>(edge)) continue;
                foreach (var sub in EntityManager.GetBuffer<SubLane>(edge, true))
                {
                    var id = sub.m_SubLane;
                    if (!Live<EdgeLane>(id) || (PublicRailTypes(id) & types) == 0) continue;
                    var p = EntityManager.GetComponentData<Lane>(id);
                    if (p.m_StartNode.Equals(joint) || p.m_EndNode.Equals(joint)) return id;
                }
            }
            return Entity.Null;
        }

        void RecordPort(Entity node, Entity turn, PathNode inner, TrackTypes types,
            List<MainLine> alternatives, Dictionary<Entity, List<SwitchPort>> ports)
        {
            if (alternatives.Count == 0) return;
            Entity edgeLane = EdgeLaneAt(node, inner, types);
            if (edgeLane == Entity.Null || EntityManager.GetComponentData<Curve>(edgeLane).m_Length > 150f) return;
            if (!ports.TryGetValue(edgeLane, out var entries)) ports.Add(edgeLane, entries = new List<SwitchPort>());
            foreach (var main in alternatives) entries.Add(new SwitchPort { joint = inner, turn = turn, main = main });
        }

        void FindSwitch(Entity lane, TrackLaneFlags flags, Dictionary<Entity, float> targets,
            Dictionary<Entity, List<SwitchPort>> ports, List<MainLine> left, List<MainLine> right)
        {
            var types = PublicRailTypes(lane);
            if (types == TrackTypes.None) return;
            var path = EntityManager.GetComponentData<Lane>(lane);
            Entity node = OwnerOf(lane);
            if (!Live<Node>(node) || !EntityManager.HasBuffer<ConnectedEdge>(node) || path.m_StartNode.Equals(path.m_EndNode))
                return;
            left.Clear();
            right.Clear();
            foreach (var overlap in EntityManager.GetBuffer<LaneOverlap>(lane, true))
            {
                const OverlapFlags merges = OverlapFlags.MergeStart | OverlapFlags.MergeEnd;
                var other = overlap.m_Other;
                if ((overlap.m_Flags & OverlapFlags.Track) == 0 || (overlap.m_Flags & merges) == 0 ||
                    other == lane || OwnerOf(other) != node || !Live<NodeLane>(other) || (PublicRailTypes(other) & types) == 0) continue;
                if ((overlap.m_Flags & OverlapFlags.MergeStart) != 0 && TryMainLine(other, path.m_StartNode, out var a) &&
                    !a.far.Equals(path.m_EndNode)) left.Add(a);
                if ((overlap.m_Flags & OverlapFlags.MergeEnd) != 0 && TryMainLine(other, path.m_EndNode, out var b) &&
                    !b.far.Equals(path.m_StartNode)) right.Add(b);
            }
            if ((flags & TrackLaneFlags.DoubleSwitch) != 0)
            {
                foreach (var a in left)
                    foreach (var b in right)
                        if (a.lane != b.lane && ParallelTracks(a.start.xz, a.end.xz, b.end.xz, b.start.xz))
                            AddBend(targets, lane, math.max(a.bend, b.bend));
            }
            if (EntityManager.GetBuffer<ConnectedEdge>(node, true).Length < 3) return;
            RecordPort(node, lane, path.m_EndNode, types, left, ports);
            RecordPort(node, lane, path.m_StartNode, types, right, ports);
        }

        internal static bool JoinsParallelMains(float2 a, float2 b, float2 c, float2 d, float2 firstJoint, float2 lastJoint)
        {
            // Two ordinary switches at opposite ends of a short connecting edge.
            // a→b points into the first switch, c→d points out of the second.
            var f = math.normalizesafe(b - a);
            var g = math.normalizesafe(d - c);
            if (math.dot(f, g) < 0.966f) return false;
            var axis = math.normalizesafe(f + g);
            var side = new float2(-axis.y, axis.x);
            float shift = math.dot(d - a, side);
            float run = math.dot(d - a, axis);
            float limit = math.abs(shift);
            if (limit < 1.25f || limit > 20f || run <= limit || run > 200f) return false;
            // Each turn must deflect toward the other main. Straight approaches
            // between unrelated switches and a passing siding returning to the
            // same main fail this same-side test.
            return math.dot(firstJoint - a, new float2(-f.y, f.x)) * math.sign(shift) > 0.1f &&
                math.dot(d - lastJoint, new float2(-g.y, g.x)) * math.sign(shift) > 0.1f;
        }

        void FindCrossovers(Dictionary<Entity, float> targets)
        {
            // Topology and facility ownership stay fixed during this synchronous scan.
            crossoverRailTypes.Clear();
            var ports = new Dictionary<Entity, List<SwitchPort>>();
            var left = new List<MainLine>();
            var right = new List<MainLine>();
            using (var ids = switchLanes.ToEntityArray(Allocator.Temp))
            using (var tracks = switchLanes.ToComponentDataArray<TrackLane>(Allocator.Temp))
            {
                for (int i = 0; i < ids.Length; i++)
                {
                    var flags = tracks[i].m_Flags;
                    if ((flags & TrackLaneFlags.Switch) != 0)
                        FindSwitch(ids[i], flags, targets, ports, left, right);
                }
            }
            foreach (var item in ports)
            {
                var edge = EntityManager.GetComponentData<Lane>(item.Key);
                var curve = EntityManager.GetComponentData<Curve>(item.Key).m_Bezier;
                foreach (var first in item.Value)
                    foreach (var last in item.Value)
                    {
                        if (!first.joint.Equals(edge.m_StartNode) || !last.joint.Equals(edge.m_EndNode) ||
                            OwnerOf(first.turn) == OwnerOf(last.turn)) continue;
                        var a = first.main;
                        var b = last.main;
                        if (!JoinsParallelMains(a.start.xz, a.end.xz, b.end.xz, b.start.xz, curve.a.xz, curve.d.xz)) continue;
                        float bend = math.max(a.bend, b.bend);
                        AddBend(targets, first.turn, bend);
                        AddBend(targets, item.Key, bend);
                        AddBend(targets, last.turn, bend);
                    }
            }
        }

        internal static float CrossoverTarget(float current, float native, float mainline, bool ours)
        {
            if (!math.isfinite(current) || !math.isfinite(native) || native < 0f ||
                (!ours && math.abs(current - native) > 0.000001f)) return float.NaN;
            return math.min(native, mainline);
        }

        void TickCrossovers()
        {
            if (BatchRunning || settleFrames > 0 || (!crossoverEnabled && crossoverChanges.Count == 0) ||
                UnityEngine.Time.unscaledTime < nextCrossoverCheck) return;
            nextCrossoverCheck = UnityEngine.Time.unscaledTime + 5f;
            var targets = new Dictionary<Entity, float>();
            if (crossoverEnabled) FindCrossovers(targets);
            int matched = targets.Count;
            foreach (var current in crossoverChanges)
                if (!targets.ContainsKey(current.Key)) targets.Add(current.Key, float.PositiveInfinity);

            foreach (var candidate in targets)
            {
                Entity lane = candidate.Key;
                if (!Live<TrackLane>(lane) || SpeedSetting(lane) != null)
                {
                    crossoverChanges.Remove(lane);
                    continue;
                }
                var track = EntityManager.GetComponentData<TrackLane>(lane);
                float native = NativeCrossoverBend(lane);
                bool ours = crossoverChanges.TryGetValue(lane, out float applied) && applied == track.m_Curviness;
                // Compare against the exact lane-generator formula. An external
                // writer's value stays in force. If the prefab or curve is temporarily
                // unavailable, retain our ownership so a later tick can undo our write.
                float target = CrossoverTarget(track.m_Curviness, native, candidate.Value, ours);
                if (!math.isfinite(target))
                {
                    if (!ours) crossoverChanges.Remove(lane);
                    continue;
                }
                if (target < native) crossoverChanges[lane] = target;
                else crossoverChanges.Remove(lane);
                if (track.m_Curviness == target) continue;
                track.m_Curviness = target;
                EntityManager.SetComponentData(lane, track);
            }
            crossoverCount.Update(crossoverChanges.Count);
            if (crossoverMapFilter != TrackTypes.None) RefreshCrossoverMap();
            if (matched != lastMatched || crossoverChanges.Count != lastAdjusted)
            {
                lastMatched = matched;
                lastAdjusted = crossoverChanges.Count;
                string sample = "";
                if (lastAdjusted > 0)
                {
                    var models = SpeedModels();
                    foreach (var item in crossoverChanges)
                    {
                        float native = NativeCrossoverBend(item.Key);
                        if (!math.isfinite(native)) continue;
                        sample = string.Format(CultureInfo.InvariantCulture, " sampleLane={0} nativeBend={1:G6} mainlineBend={2:G6}", item.Key.Index, native, item.Value);
                        if (!TrySpeedEffect(item.Key, native, models, out var p)) continue;
                        float cap = 3.6f * math.min(p.model.m_MaxSpeed, Game.Vehicles.VehicleUtils.GetMaxDriveSpeed(p.model, p.limit, item.Value));
                        sample += string.Format(CultureInfo.InvariantCulture, " nativeCapKph={0:F1} mainlineCapKph={1:F1}", p.Cap(100), cap);
                        break;
                    }
                }
                UnityEngine.Debug.Log("[Rail Operations] Crossovers enabled=" + crossoverEnabled + " matchedLanes=" + matched + " adjustedLanes=" + lastAdjusted + sample);
            }
        }

        void WriteCrossovers<TWriter>(TWriter writer) where TWriter : IWriter
        {
            writer.Write(crossoverEnabled);
            writer.Write(crossoverChanges.Count);
            foreach (var item in crossoverChanges) { writer.Write(item.Key); writer.Write(item.Value); }
        }

        void ReadCrossovers<TReader>(TReader reader) where TReader : IReader
        {
            ResetCrossovers();
            reader.Read(out crossoverEnabled);
            reader.Read(out int count);
            for (int i = 0; i < count; i++)
            {
                reader.Read(out Entity lane);
                reader.Read(out float value);
                if (lane != Entity.Null && math.isfinite(value) && value >= 0) crossoverChanges[lane] = value;
            }
            crossoverOption.Update(crossoverEnabled);
            crossoverCount.Update(crossoverChanges.Count);
        }
    }
}
