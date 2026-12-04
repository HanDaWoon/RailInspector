using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Routes;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using BoardingStop = Game.Routes.TransportStop;
using TrackLane = Game.Net.TrackLane;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        const string ScheduledStopKind = "예정 정차";
        EntityQuery scheduledLines;

        static bool IsScheduledStop(Finding row) { return row.kind == ScheduledStopKind; }

        void SetupStationStops()
        {
            scheduledLines = GetEntityQuery(new EntityQueryDesc {
                All = new[] { ComponentType.ReadOnly<Route>(), ComponentType.ReadOnly<TransportLine>(),
                    ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<RouteWaypoint>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() }
            });
        }

        void AddScheduledStops()
        {
            var stops = new Dictionary<Entity, (float3 position, TrackTypes type, int lines)>();
            var stopsOnLine = new HashSet<Entity>();
            using (var lines = scheduledLines.ToEntityArray(Allocator.Temp))
            {
                foreach (var line in lines)
                {
                    var route = EntityManager.GetComponentData<Route>(line);
                    if ((route.m_Flags & RouteFlags.Complete) == 0 || RouteUtils.CheckOption(route, RouteOption.Inactive)) continue;
                    var prefab = EntityManager.GetComponentData<PrefabRef>(line).m_Prefab;
                    if (!Live<TransportLineData>(prefab)) continue;
                    var data = EntityManager.GetComponentData<TransportLineData>(prefab);
                    if (!data.m_PassengerTransport) continue;
                    var type = data.m_TransportType == TransportType.Tram ? TrackTypes.Tram :
                        data.m_TransportType == TransportType.Train ? TrackTypes.Train : TrackTypes.None;
                    if (type == TrackTypes.None) continue;

                    stopsOnLine.Clear();
                    foreach (var entry in EntityManager.GetBuffer<RouteWaypoint>(line, true))
                    {
                        var waypoint = entry.m_Waypoint;
                        if (!Live<Connected>(waypoint)) continue;
                        var stop = EntityManager.GetComponentData<Connected>(waypoint).m_Connected;
                        // A pass-through waypoint can be connected to an ordinary network entity.
                        // Train boarding uses this exact connection and requires BoardingVehicle.
                        if (!Live<BoardingVehicle>(stop) || !Live<BoardingStop>(stop)) continue;
                        if ((EntityManager.GetComponentData<BoardingStop>(stop).m_Flags & StopFlags.Active) == 0) continue;
                        if (type == TrackTypes.Tram ? !Live<TramStop>(stop) : !Live<TrainStop>(stop)) continue;
                        if (stopsOnLine.Contains(stop)) continue;
                        if (stops.TryGetValue(stop, out var existing))
                            stops[stop] = (existing.position, existing.type | type, existing.lines + 1);
                        else if (TryStopPosition(waypoint, stop, out var position))
                            stops.Add(stop, (position, type, 1));
                        else continue;
                        stopsOnLine.Add(stop);
                    }
                }
            }
            foreach (var pair in stops)
            {
                var stop = pair.Value;
                Add(pair.Key, stop.type, ScheduledStopKind, L("정차 노선 ", "Lines stopping here: ") + stop.lines + L("개", ""), 0f, stop.position);
                results[results.Count - 1].diagnosis = L("여객 노선에 지정된 승하차 지점입니다. 이곳에 정차하는 차량은 접근하면서 제동합니다.", "Passenger boarding point. Vehicles stopping here brake on approach.");
            }
        }

        bool TryStopPosition(Entity waypoint, Entity stop, out float3 position)
        {
            // RoutePathSystem targets the arrival waypoint's StartLane / StartCurvePos.
            if (Live<RouteLane>(waypoint))
            {
                var path = EntityManager.GetComponentData<RouteLane>(waypoint);
                if (Live<TrackLane>(path.m_StartLane) && Live<Curve>(path.m_StartLane) &&
                    path.m_StartCurvePos >= 0f && path.m_StartCurvePos <= 1f)
                {
                    var curve = EntityManager.GetComponentData<Curve>(path.m_StartLane);
                    position = MathUtils.Position(curve.m_Bezier, path.m_StartCurvePos);
                    if (math.all(math.isfinite(position))) return true;
                }
            }
            if (Live<Game.Objects.Transform>(stop))
                position = EntityManager.GetComponentData<Game.Objects.Transform>(stop).m_Position;
            else if (Live<Position>(waypoint))
                position = EntityManager.GetComponentData<Position>(waypoint).m_Position;
            else { position = default(float3); return false; }
            return math.all(math.isfinite(position));
        }
    }
}
