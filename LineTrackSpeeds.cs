using System;
using System.Collections.Generic;
using System.Globalization;
using Colossal.UI.Binding;
using Game.Net;
using Game.Pathfind;
using Game.Prefabs;
using Game.Routes;
using Game.UI;
using Game.Vehicles;
using Newtonsoft.Json;
using Unity.Collections;
using Unity.Entities;
using TrackLane = Game.Net.TrackLane;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        sealed class SpeedLineOption
        {
            public int id, version;
            public string label, kind;
            [JsonIgnore] public int number;
        }

        ValueBinding<string> lineTrackSpeeds;
        Entity selectedSpeedLine;
        bool speedLinesVisible;
        float nextSpeedLinesCheck;
        string lastSpeedLinesReport;

        void SetupLineTrackSpeeds()
        {
            AddBinding(lineTrackSpeeds = new ValueBinding<string>(Group, "lineTrackSpeeds", "{}"));
            AddBinding(new TriggerBinding<int, int>(Group, "selectSpeedLine", SelectSpeedLine));
            AddBinding(new TriggerBinding(Group, "refreshSpeedLines", RefreshSpeedLines));
            AddBinding(new TriggerBinding<bool>(Group, "showSpeedLines", ShowSpeedLines));
        }

        void ClearLineTrackSpeeds()
        {
            selectedSpeedLine = Entity.Null;
            speedLinesVisible = false;
            lastSpeedLinesReport = null;
            lineTrackSpeeds.Update("{}");
        }

        void ShowSpeedLines(bool visible)
        {
            speedLinesVisible = visible;
            if (visible) RefreshSpeedLines();
        }

        void SelectSpeedLine(int id, int version)
        {
            if (!speedLinesVisible) return;
            var line = new Entity { Index = id, Version = version };
            selectedSpeedLine = id != 0 && SpeedLineType(line) != TrackTypes.None ? line : Entity.Null;
            RefreshSpeedLines();
        }

        void TickLineTrackSpeeds()
        {
            if (speedLinesVisible && UnityEngine.Time.unscaledTime >= nextSpeedLinesCheck) RefreshSpeedLines();
        }

        TrackTypes SpeedLineType(Entity line)
        {
            if (!Live<Route>(line) || !Live<TransportLine>(line) || !Live<PrefabRef>(line) ||
                (EntityManager.GetComponentData<Route>(line).m_Flags & RouteFlags.Complete) == 0) return TrackTypes.None;
            var prefab = EntityManager.GetComponentData<PrefabRef>(line).m_Prefab;
            if (!Live<TransportLineData>(prefab)) return TrackTypes.None;
            var data = EntityManager.GetComponentData<TransportLineData>(prefab);
            if (!data.m_PassengerTransport) return TrackTypes.None;
            switch (data.m_TransportType)
            {
                case TransportType.Tram: return TrackTypes.Tram;
                case TransportType.Train: return TrackTypes.Train;
                default: return TrackTypes.None;
            }
        }

        static string SpeedLineKind(TrackTypes type) => type == TrackTypes.Tram ? "tram" : "train";

        void RefreshSpeedLines()
        {
            if (!speedLinesVisible) return;
            nextSpeedLinesCheck = UnityEngine.Time.unscaledTime + 5f;
            var lines = new List<SpeedLineOption>();
            var names = World.GetExistingSystemManaged<NameSystem>();
            TrackTypes selectedType = TrackTypes.None;
            using (var routes = scheduledLines.ToEntityArray(Allocator.Temp))
            {
                foreach (var line in routes)
                {
                    var type = SpeedLineType(line);
                    if (type == TrackTypes.None) continue;
                    int number = Live<RouteNumber>(line) ? EntityManager.GetComponentData<RouteNumber>(line).m_Number : 0;
                    string label;
                    if (names == null || !names.TryGetCustomName(line, out label) || string.IsNullOrWhiteSpace(label))
                        label = (type == TrackTypes.Tram ? L("트램 ", "Tram ") : L("여객열차 ", "Passenger train ")) + (number > 0 ? number + L("번", "") : "#" + line.Index);
                    lines.Add(new SpeedLineOption { id = line.Index, version = line.Version, kind = SpeedLineKind(type), number = number, label = label });
                    if (line == selectedSpeedLine) selectedType = type;
                }
            }
            lines.Sort((a, b) => {
                int result = string.CompareOrdinal(a.kind, b.kind);
                if (result == 0) result = a.number.CompareTo(b.number);
                return result == 0 ? a.id.CompareTo(b.id) : result;
            });
            var limits = new SortedDictionary<float, int>();
            var lanesOnLine = new HashSet<Entity>();
            int street = 0, shared = 0, lower = 0, owned = 0;
            bool follow = false, includeRoad = false;
            float? minimum = null, target = null;
            string kind = null, status;
            if (selectedType == TrackTypes.None)
            {
                selectedSpeedLine = Entity.Null;
                status = lines.Count == 0 ? L("완성된 여객열차·트램 노선이 없습니다.", "No completed passenger train or tram lines.") : L("확인할 노선을 선택하세요.", "Select a line to inspect.");
            }
            else
            {
                kind = SpeedLineKind(selectedType);
                follow = TryGetLineSpeedRule(selectedSpeedLine, out includeRoad);
                owned = CountLineSpeedOverrides(selectedSpeedLine);
                ReadLineTrackLanes(selectedSpeedLine, selectedType, lanesOnLine, out int pending);
                target = GetSpeedLineTargetMps(selectedSpeedLine, selectedType, out status) * 3.6f;
                foreach (var lane in lanesOnLine)
                {
                    float limit = EntityManager.GetComponentData<TrackLane>(lane).m_SpeedLimit * 3.6f;
                    if (!minimum.HasValue || limit < minimum.Value) minimum = limit;
                    if (target.HasValue && limit + 0.01f < target.Value) lower++;
                    float rounded = (float)Math.Round(limit, 1);
                    limits.TryGetValue(rounded, out int count);
                    limits[rounded] = count + 1;
                    if (selectedType == TrackTypes.Tram && IsRoadTrackLane(lane)) street++;
                    if (selectedType == TrackTypes.Tram && Live<Game.Net.CarLane>(lane)) shared++;
                }
                if (lanesOnLine.Count != 0)
                {
                    var bands = new List<string>();
                    foreach (var pair in limits)
                        bands.Add(pair.Key.ToString("0.#", CultureInfo.CurrentCulture) + " km/h " + pair.Value + L("개", ""));
                    status += L(" · 선로 제한 분포 ", " · Track speed limits: ") + string.Join(", ", bands);
                    if (selectedType == TrackTypes.Tram)
                        status += L(" · 도로 위 ", " · Street-running lanes: ") + street + L("개(자동차와 같은 차로 ", " (shared with cars: ") + shared + L("개), 독립 선로 ", "), dedicated lanes: ") + (lanesOnLine.Count - street) + L("개", "");
                }
                else status += L(" · 확인된 건물 외부 선로가 없습니다.", " · No confirmed tracks outside buildings.");
                if (pending > 0) status += L(" · 경로 미확정 ", " · Pending path segments: ") + pending + L("구간(확인된 선로만 집계)", " (confirmed lanes counted only)");
            }
            string json = JsonConvert.SerializeObject(new { lines, selected = selectedSpeedLine.Index, selectedVersion = selectedSpeedLine.Version,
                kind, lower, count = lanesOnLine.Count, status, minimum, target, follow, includeRoad, owned, road = street });
            if (json == lastSpeedLinesReport) return;
            lastSpeedLinesReport = json;
            lineTrackSpeeds.Update(json);
        }

        // A segment holds an ordered path of actual lane targets. Expanding its edges would
        // include parallel or opposite-direction lanes that the route never uses.
        void ReadLineTrackLanes(Entity line, TrackTypes type, HashSet<Entity> result, out int pending)
        {
            result.Clear();
            pending = 0;
            if (!EntityManager.HasBuffer<RouteSegment>(line)) { pending++; return; }
            var segments = EntityManager.GetBuffer<RouteSegment>(line, true);
            if (segments.Length == 0) { pending++; return; }
            const PathFlags invalid = PathFlags.Pending | PathFlags.Failed | PathFlags.Obsolete | PathFlags.Scheduled |
                PathFlags.Stuck | PathFlags.DivertObsolete | PathFlags.CachedObsolete;
            foreach (var entry in segments)
            {
                Entity segment = entry.m_Segment;
                if (!Live<Game.Routes.Segment>(segment) || !EntityManager.HasBuffer<PathElement>(segment) ||
                    !Live<PathInformation>(segment) || (EntityManager.GetComponentData<PathInformation>(segment).m_State & invalid) != 0 ||
                    (Live<PathOwner>(segment) && (EntityManager.GetComponentData<PathOwner>(segment).m_State & invalid) != 0))
                { pending++; continue; }
                var path = EntityManager.GetBuffer<PathElement>(segment, true);
                if (path.Length == 0) { pending++; continue; }
                bool foundTrack = false, incomplete = false;
                for (int i = 0; i < path.Length; i++)
                {
                    Entity lane = path[i].m_Target;
                    if (result.Contains(lane)) { foundTrack = true; continue; }
                    if (!Live<TrackLane>(lane))
                    {
                        // Stops and waypoints may be terminal targets. An unknown intermediate target
                        // is not enough evidence that this whole path is safe to apply a rule to.
                        if (!IsCurrent(lane) || (i != 0 && i != path.Length - 1)) incomplete = true;
                        continue;
                    }
                    if (!Live<Lane>(lane) || !Live<PrefabRef>(lane)) { incomplete = true; continue; }
                    var prefab = EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab;
                    if (!Live<TrackLaneData>(prefab) || (EntityManager.GetComponentData<TrackLaneData>(prefab).m_TrackTypes & type) == 0)
                    { incomplete = true; continue; }
                    foundTrack = true;
                    if (IsBuildingTrack(lane)) continue;
                    float speed = EntityManager.GetComponentData<TrackLane>(lane).m_SpeedLimit;
                    if (!float.IsNaN(speed) && !float.IsInfinity(speed) && speed >= 0) result.Add(lane);
                    else incomplete = true;
                }
                if (!foundTrack || incomplete) pending++;
            }
        }

        bool TryCollectSpeedLine(Entity line, HashSet<Entity> trackLanes, out float targetMps, out bool complete)
        {
            targetMps = 0;
            complete = false;
            trackLanes.Clear();
            var type = SpeedLineType(line);
            if (type == TrackTypes.None || RouteUtils.CheckOption(EntityManager.GetComponentData<Route>(line), RouteOption.Inactive))
                return false;
            var speed = GetSpeedLineTargetMps(line, type, out _);
            if (!speed.HasValue) return false;
            targetMps = speed.Value;
            ReadLineTrackLanes(line, type, trackLanes, out int pending);
            complete = pending == 0;
            return true;
        }

        bool IsRoadTrackLane(Entity lane)
        {
            if (!Live<PrefabRef>(lane)) return false;
            var prefab = EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab;
            if (!Live<TrackLaneData>(prefab) || (EntityManager.GetComponentData<TrackLaneData>(prefab).m_TrackTypes & TrackTypes.Tram) == 0)
                return false;
            if (Live<Game.Net.CarLane>(lane)) return true;
            Entity owner = OwnerOf(lane);
            if (Live<Road>(owner)) return true;
            if (!Live<Node>(owner) || !Live<NodeLane>(lane) || !EntityManager.HasBuffer<ConnectedEdge>(owner)) return false;
            var path = EntityManager.GetComponentData<Lane>(lane);
            int start = path.m_StartNode.GetOwnerIndex(), end = path.m_EndNode.GetOwnerIndex();
            foreach (var link in EntityManager.GetBuffer<ConnectedEdge>(owner, true))
                if ((link.m_Edge.Index == start || link.m_Edge.Index == end) && Live<Road>(link.m_Edge)) return true;
            return false;
        }

        float? ReadLineModelSpeed(Entity model, TrackTypes type)
        {
            if (!Live<TrainData>(model)) return null;
            var data = EntityManager.GetComponentData<TrainData>(model);
            return (data.m_TrackType & type) != 0 && data.m_MaxSpeed > 0 && !float.IsInfinity(data.m_MaxSpeed) ? (float?)data.m_MaxSpeed : null;
        }

        float? ReadLineVehicleSpeed(Entity vehicle, TrackTypes type)
        {
            if (!Live<PrefabRef>(vehicle)) return null;
            var speed = ReadLineModelSpeed(EntityManager.GetComponentData<PrefabRef>(vehicle).m_Prefab, type);
            if (!speed.HasValue || !EntityManager.HasBuffer<LayoutElement>(vehicle)) return speed;
            foreach (var item in EntityManager.GetBuffer<LayoutElement>(vehicle, true))
            {
                if (!Live<PrefabRef>(item.m_Vehicle)) return null;
                var car = ReadLineModelSpeed(EntityManager.GetComponentData<PrefabRef>(item.m_Vehicle).m_Prefab, type);
                if (!car.HasValue) return null;
                speed = Math.Min(speed.Value, car.Value);
            }
            return speed;
        }

        float? ReadAssignedLineSpeed(Entity model, TrackTypes type)
        {
            var speed = ReadLineModelSpeed(model, type);
            if (!speed.HasValue || !EntityManager.HasBuffer<VehicleCarriageElement>(model)) return speed;
            foreach (var item in EntityManager.GetBuffer<VehicleCarriageElement>(model, true))
            {
                if (item.m_Count.x <= 0) continue;
                var car = ReadLineModelSpeed(item.m_Prefab, type);
                if (!car.HasValue) return null;
                speed = Math.Min(speed.Value, car.Value);
            }
            return speed;
        }

        float? GetSpeedLineTargetMps(Entity line, TrackTypes type, out string basis)
        {
            float? fastest = null;
            if (EntityManager.HasBuffer<RouteVehicle>(line))
                foreach (var entry in EntityManager.GetBuffer<RouteVehicle>(line, true))
                {
                    var speed = ReadLineVehicleSpeed(entry.m_Vehicle, type);
                    if (speed.HasValue && (!fastest.HasValue || speed.Value > fastest.Value)) fastest = speed;
                }
            if (fastest.HasValue) { basis = L("배차된 차량 중 가장 빠른 편성 기준", "Based on the fastest assigned consist"); return fastest; }
            if (EntityManager.HasBuffer<VehicleModel>(line))
                foreach (var model in EntityManager.GetBuffer<VehicleModel>(line, true))
                {
                    var speed = ReadAssignedLineSpeed(model.m_PrimaryPrefab, type);
                    if (speed.HasValue && (!fastest.HasValue || speed.Value > fastest.Value)) fastest = speed;
                }
            if (fastest.HasValue) { basis = L("배차 편성 미확인 · 지정 모델의 선두차와 필수 객차 기준(가장 빠른 모델)", "Assigned consist unknown. Based on the engine and required cars of the fastest configured model."); return fastest; }
            basis = L("차량 최고속도를 확인할 수 없습니다.", "Vehicle top speed is unavailable.");
            return null;
        }
    }
}
