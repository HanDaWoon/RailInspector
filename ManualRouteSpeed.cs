using System;
using System.Collections.Generic;
using Colossal.UI.Binding;
using Game.Net;
using Game.Prefabs;
using Newtonsoft.Json;
using Unity.Entities;
using Unity.Mathematics;
using PathNode = Game.Pathfind.PathNode;
using SubLane = Game.Net.SubLane;
using TrackLane = Game.Net.TrackLane;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        sealed class RouteSpeedLane
        {
            public LaneAddress address;
            public float bend, limit, baseline;
            public int factor;
            public bool adjustable;
            public SpeedProfile profile;
        }

        ValueBinding<string> routeSpeed;
        Dictionary<Entity, RouteSpeedLane> routeSpeedOffer;

        void SetupRouteSpeed()
        {
            AddBinding(routeSpeed = new ValueBinding<string>(Group, "routeSpeed", "{}"));
            AddBinding(new TriggerBinding<int, int, int>(Group, "setRouteSpeedFactor", SetRouteSpeedFactor));
        }

        void ClearRouteSpeed()
        {
            routeSpeedOffer = null;
            routeSpeed.Update("{}");
        }

        TrackTypes RouteLaneTypes(Entity lane, Entity owner)
        {
            if (!Live<TrackLane>(lane) || !Live<Lane>(lane) || !Live<Curve>(lane) || !Live<PrefabRef>(lane) ||
                OwnerOf(lane) != owner || IsBuildingTrack(lane)) return TrackTypes.None;
            var flags = EntityManager.GetComponentData<TrackLane>(lane).m_Flags;
            if ((flags & (TrackLaneFlags.Station | TrackLaneFlags.LevelCrossing)) != 0) return TrackTypes.None;
            var prefab = EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab;
            if (!Live<TrackLaneData>(prefab)) return TrackTypes.None;
            var types = EntityManager.GetComponentData<TrackLaneData>(prefab).m_TrackTypes;
            return (types & ~manualTypes) != 0 ? TrackTypes.None : types;
        }

        static void RegisterRouteEnd(Dictionary<PathNode, TrackTypes> ends, PathNode end, TrackTypes types)
        {
            ends.TryGetValue(end, out var previous);
            ends[end] = previous | types;
        }

        static void RegisterTurn(Dictionary<PathNode, PathNode> links, HashSet<PathNode> ambiguous, PathNode a, PathNode b)
        {
            if (!links.TryGetValue(a, out var neighbor)) links.Add(a, b);
            else if (!neighbor.Equals(b)) ambiguous.Add(a);
        }

        // A node-owned train movement belongs to the route only if it actually
        // connects the selected edge lanes and neither end offers another turn.
        void AddRouteContinuations(Entity node, Dictionary<PathNode, TrackTypes> left,
            Dictionary<PathNode, TrackTypes> right, HashSet<Entity> lanesOnRoute)
        {
            if (!EntityManager.HasBuffer<SubLane>(node)) return;
            var links = new Dictionary<PathNode, PathNode>();
            var ambiguous = new HashSet<PathNode>();
            var subs = EntityManager.GetBuffer<SubLane>(node, true);
            foreach (var sub in subs)
            {
                var id = sub.m_SubLane;
                if (!Live<TrackLane>(id) || !Live<NodeLane>(id) || !Live<Lane>(id) || OwnerOf(id) != node) continue;
                var lane = EntityManager.GetComponentData<Lane>(id);
                RegisterTurn(links, ambiguous, lane.m_StartNode, lane.m_EndNode);
                RegisterTurn(links, ambiguous, lane.m_EndNode, lane.m_StartNode);
            }
            const TrackLaneFlags turnout = TrackLaneFlags.DiamondCrossing | TrackLaneFlags.Switch |
                TrackLaneFlags.DoubleSwitch | TrackLaneFlags.MergingTraffic | TrackLaneFlags.CrossingTraffic;
            foreach (var sub in subs)
            {
                var id = sub.m_SubLane;
                var types = RouteLaneTypes(id, node);
                if (types == TrackTypes.None || !Live<NodeLane>(id) ||
                    (EntityManager.GetComponentData<TrackLane>(id).m_Flags & turnout) != 0) continue;
                var lane = EntityManager.GetComponentData<Lane>(id);
                var a = lane.m_StartNode;
                var b = lane.m_EndNode;
                if (a.Equals(b) || ambiguous.Contains(a) || ambiguous.Contains(b)) continue;
                bool al = left.TryGetValue(a, out var aLeft), ar = right.TryGetValue(a, out var aRight);
                bool bl = left.TryGetValue(b, out var bLeft), br = right.TryGetValue(b, out var bRight);
                if (al && !ar && br && !bl && (types & aLeft & bRight) != 0 ||
                    ar && !al && bl && !br && (types & aRight & bLeft) != 0)
                    lanesOnRoute.Add(id);
            }
        }

        bool CollectRouteSpeedLanes(HashSet<Entity> targets)
        {
            if (manualEdges.Count == 0 || manualNodes.Count != manualEdges.Count + 1 ||
                new HashSet<Entity>(manualNodes).Count != manualNodes.Count) return false;
            Dictionary<PathNode, TrackTypes> previous = null;
            for (int i = 0; i < manualEdges.Count; i++)
            {
                Entity edge = manualEdges[i], from = manualNodes[i], to = manualNodes[i + 1];
                var current = ReadGradeEdge(edge, manualTypes);
                if (current == null || current.ends.m_Start != from && current.ends.m_End != from || current.Other(from) != to)
                    return false;
                if (i > 0)
                {
                    if (!CanExtendThrough(from)) return false;
                    var links = EntityManager.GetBuffer<ConnectedEdge>(from, true);
                    if (!(links[0].m_Edge == manualEdges[i - 1] && links[1].m_Edge == edge ||
                        links[1].m_Edge == manualEdges[i - 1] && links[0].m_Edge == edge)) return false;
                }
                var ends = new Dictionary<PathNode, TrackTypes>();
                foreach (var sub in EntityManager.GetBuffer<SubLane>(edge, true))
                {
                    Entity id = sub.m_SubLane;
                    var types = RouteLaneTypes(id, edge);
                    if (types == TrackTypes.None || !Live<EdgeLane>(id)) continue;
                    var lane = EntityManager.GetComponentData<Lane>(id);
                    RegisterRouteEnd(ends, lane.m_StartNode, types);
                    RegisterRouteEnd(ends, lane.m_EndNode, types);
                    targets.Add(id);
                }
                if (previous != null) AddRouteContinuations(from, previous, ends, targets);
                previous = ends;
            }
            return true;
        }

        Dictionary<Entity, RouteSpeedLane> MeasureRouteSpeed(out string detail)
        {
            var targets = new HashSet<Entity>();
            detail = L("속도를 조정할 연결 선로를 선택하세요.", "Select connected tracks to adjust their curve slowdown.");
            if (!CollectRouteSpeedLanes(targets)) return null;
            var result = new Dictionary<Entity, RouteSpeedLane>();
            var models = SpeedModels();
            var addresses = new Dictionary<Entity, LaneAddress>();
            int active = 0, adjustable = 0;
            foreach (var lane in targets)
            {
                var track = EntityManager.GetComponentData<TrackLane>(lane);
                var setting = SpeedSetting(lane);
                float baseline = setting == null ? OriginalCrossoverBend(lane, track.m_Curviness) : setting.baseline;
                var data = new RouteSpeedLane { address = Address(lane, addresses), bend = track.m_Curviness,
                    limit = track.m_SpeedLimit, baseline = baseline, factor = setting == null ? 100 : setting.factor };
                if (setting != null && track.m_Curviness != setting.applied)
                {
                    detail = L("속도 설정이 바뀐 주행선이 있습니다. 다시 검사한 뒤 구간을 선택하세요.", "A lane's speed setting changed. Rescan, then select the section again.");
                    return null;
                }
                data.adjustable = TrySpeedEffect(lane, baseline, models, out data.profile);
                result.Add(lane, data);
                if (setting != null) active++;
                if (data.adjustable) adjustable++;
            }
            detail = string.Format(L("선택한 선로 {0}개의 주행선 {1}개 중 곡선 감속이 있는 주행선 {2}개, 속도 설정 중 {3}개.", "{0} selected track sections contain {1} lanes. {2} have curve slowdown and {3} have an override."),
                manualEdges.Count, result.Count, adjustable, active);
            return result;
        }

        static bool RouteFactorChanges(RouteSpeedLane lane, int factor)
        {
            return lane.factor != factor && (factor == 100 || lane.adjustable);
        }

        void PreviewRouteSpeed()
        {
            routeSpeedOffer = MeasureRouteSpeed(out string detail);
            var counts = new int[100 / SpeedFactorStep + 1];
            RouteSpeedLane example = null;
            float largest = 0;
            int? commonFactor = null;
            if (routeSpeedOffer != null)
                foreach (var lane in routeSpeedOffer.Values)
                {
                    if (!lane.adjustable && lane.factor == 100) continue;
                    if (!commonFactor.HasValue) commonFactor = lane.factor;
                    else if (commonFactor != lane.factor) commonFactor = -1;
                    for (int i = 0; i < counts.Length; i++)
                        if (RouteFactorChanges(lane, i * SpeedFactorStep)) counts[i]++;
                    if (!lane.adjustable) continue;
                    float difference = lane.profile.Cap(0) - lane.profile.Cap(100);
                    if (example == null || difference > largest || difference == largest && lane.address.entity.Index < example.address.entity.Index)
                    {
                        largest = difference;
                        example = lane;
                    }
                }
            if (example != null)
                detail += string.Format(L(" 속도 상한 예시는 곡선 감속 해제 시 차이가 가장 큰 주행선 #{0} 기준입니다.", " The example shows lane #{0}, where removing curve slowdown gives the largest speed increase."), example.address.entity.Index);
            var options = new List<object>();
            for (int i = 0; i < counts.Length; i++)
            {
                int factor = i * SpeedFactorStep;
                bool changed = counts[i] > 0;
                options.Add(new { factor, cap = example == null ? (float?)null : example.profile.Cap(factor), changed, enabled = changed, count = counts[i] });
            }
            bool canHalf = counts[50 / SpeedFactorStep] > 0, canDisable = counts[0] > 0, canRestore = counts[100 / SpeedFactorStep] > 0;
            routeSpeed.Update(JsonConvert.SerializeObject(new { version = manualGeneration, index = manualIndex, revision = manualRevision,
                available = canHalf || canDisable || canRestore, factor = commonFactor, canHalf, canDisable, canRestore, detail, options }));
        }

        bool SameRouteSpeedOffer(Dictionary<Entity, RouteSpeedLane> fresh)
        {
            if (fresh == null || fresh.Count != routeSpeedOffer.Count) return false;
            foreach (var item in fresh)
            {
                if (!routeSpeedOffer.TryGetValue(item.Key, out var old)) return false;
                var lane = item.Value;
                if (!SameLane(item.Key, old.address) || old.factor != lane.factor || old.bend != lane.bend ||
                    old.limit != lane.limit || old.baseline != lane.baseline || old.adjustable != lane.adjustable ||
                    !old.profile.Equals(lane.profile)) return false;
            }
            return true;
        }

        // The game processes UI triggers on the main thread. Snapshot the existing records
        // and copy only records that this command can modify, before writing any lanes.
        bool CommitRouteSpeed(List<Entity> changes, int factor)
        {
            var records = speedSettings.ToArray();
            var bends = new float[changes.Count];
            var affected = new HashSet<SpeedOverride>();
            for (int i = 0; i < changes.Count; i++)
            {
                bends[i] = EntityManager.GetComponentData<TrackLane>(changes[i]).m_Curviness;
                var setting = SpeedSetting(changes[i]);
                if (setting != null) affected.Add(setting);
            }
            for (int i = 0; i < records.Length; i++)
            {
                var s = records[i];
                if (!affected.Contains(s)) continue;
                var lane = s.lane;
                records[i] = new SpeedOverride { id = s.id, factor = s.factor, baseline = s.baseline, applied = s.applied, shape = s.shape,
                    lane = new LaneAddress { entity = lane.entity, owner = lane.owner, prefab = lane.prefab, topology = lane.topology } };
            }
            int oldId = nextSpeedId, written = 0;
            try
            {
                foreach (var lane in changes)
                {
                    written++;
                    SetLaneSpeed(lane, factor);
                }
                return true;
            }
            catch (Exception error)
            {
                UnityEngine.Debug.LogException(error);
                speedSettings.Clear();
                speedSettings.AddRange(records);
                nextSpeedId = oldId;
                for (int i = written - 1; i >= 0; i--)
                {
                    var lane = changes[i];
                    var track = EntityManager.GetComponentData<TrackLane>(lane);
                    track.m_Curviness = bends[i];
                    EntityManager.SetComponentData(lane, track);
                }
                return false;
            }
        }

        void SetRouteSpeedFactor(int version, int revision, int factor)
        {
            if (!ValidSpeedFactor(factor) || !CurrentManualCommand(version, revision) || routeSpeedOffer == null) return;
            var fresh = MeasureRouteSpeed(out _);
            if (!SameRouteSpeedOffer(fresh))
            {
                RefreshManualGrade(L("주행선이 바뀌어 속도 미리보기를 갱신했습니다.", "The lanes changed. The speed preview has been refreshed."));
                return;
            }
            var changes = new List<Entity>();
            foreach (var item in fresh)
                if (RouteFactorChanges(item.Value, factor)) changes.Add(item.Key);
            if (changes.Count == 0) return;
            ClearManualGradeResult();
            bool success = CommitRouteSpeed(changes, factor);
            repairMessage = success ? string.Format(L("선택 구간의 주행선 {0}개에 굴곡 반영률 {1}%를 적용했습니다.", "Applied a curve factor of {1}% to {0} lanes in the selection."), changes.Count, factor) :
                L("속도 설정 중 오류가 발생해 이전 값으로 복구했습니다.", "Applying the speed setting failed. Previous values were restored.");
            PublishSpeedSettings();
            ClearManualGrade();
            requested = true;
        }
    }
}
