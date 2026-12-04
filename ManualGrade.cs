using System.Collections.Generic;
using Game.Net;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        List<GradeEdge> ReadManualGradeRoute(List<Entity> nodes, List<Entity> edgeIds, TrackTypes types, out string detail)
        {
            detail = L("서로 이어진 선로의 시작 노드와 끝 노드를 선택하세요.", "Select start and end nodes on connected tracks.");
            if (nodes == null || edgeIds == null || edgeIds.Count == 0 || nodes.Count != edgeIds.Count + 1) return null;
            if (new HashSet<Entity>(nodes).Count != nodes.Count || new HashSet<Entity>(edgeIds).Count != edgeIds.Count)
            {
                detail = L("같은 노드를 두 번 지나는 구간입니다. 양 끝이 다른 구간을 선택하세요.", "This selection passes through the same node twice. Choose a section with distinct endpoints.");
                return null;
            }

            var route = new List<GradeEdge>(edgeIds.Count);
            for (int i = 0; i < edgeIds.Count; i++)
            {
                Entity from = nodes[i], to = nodes[i + 1];
                var edge = ReadGradeEdge(edgeIds[i], types);
                if (edge == null || IsBuildingOwned(edgeIds[i]) ||
                    !(edge.ends.m_Start == from && edge.ends.m_End == to || edge.ends.m_Start == to && edge.ends.m_End == from))
                {
                    detail = string.Format(L("#{0}와 #{1}을 잇는 편집 가능한 선로를 확인할 수 없습니다.", "No editable track links nodes #{0} and #{1}."), from.Index, to.Index);
                    return null;
                }
                var shape = edge.original.m_Bezier;
                if (!math.all(math.isfinite(new float4(shape.a.y, shape.b.y, shape.c.y, shape.d.y))) ||
                    !math.isfinite(EntityManager.GetComponentData<Node>(from).m_Position.y) ||
                    !math.isfinite(EntityManager.GetComponentData<Node>(to).m_Position.y))
                {
                    detail = L("선택한 선로의 높이를 읽을 수 없습니다.", "Unable to read the selected track elevations.");
                    return null;
                }
                if (i > 0)
                {
                    var previous = route[i - 1];
                    detail = string.Format(L("노드 #{0}은 분기점이거나 고정되어 있습니다. 이 노드를 구간의 끝으로 선택하세요.", "Node #{0} is a branch or fixed node. Use it as an endpoint."), from.Index);
                    if (!Movable(from) || !EntityManager.HasBuffer<ConnectedEdge>(from)) return null;
                    var links = EntityManager.GetBuffer<ConnectedEdge>(from, true);
                    if (links.Length != 2 || !(links[0].m_Edge == previous.id && links[1].m_Edge == edge.id ||
                        links[1].m_Edge == previous.id && links[0].m_Edge == edge.id)) return null;
                }
                route.Add(edge);
            }
            detail = null;
            return route;
        }

        Layer RequiredNetLayers(Entity network)
        {
            if (!EntityManager.HasComponent<PrefabRef>(network)) return 0;
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(network).m_Prefab;
            return EntityManager.HasComponent<NetData>(prefab) ? EntityManager.GetComponentData<NetData>(prefab).m_RequiredLayers : 0;
        }

        Plan PlanManualGrade(List<Entity> nodes, List<Entity> edgeIds, TrackTypes types, out string detail)
        {
            var route = ReadManualGradeRoute(nodes, edgeIds, types, out detail);
            if (route == null) return null;
            float totalRun = 0f;
            foreach (var edge in route) totalRun += edge.run;
            float startY = route[0].Height(nodes[0]);
            float endY = route[route.Count - 1].Height(nodes[nodes.Count - 1]);
            float grade = (endY - startY) / totalRun;

            var plan = new Plan();
            var boundaryProfiles = new Dictionary<Entity, Profile>();
            var boundaryNodes = new List<string>(2);
            float run = 0f, fromY = startY, maxShift = 0f, peakBefore = 0f, peakAfter = 0f;
            float centerBefore = 0f, centerAfter = 0f;
            var seamDetails = new List<string>();
            bool street = false, steep = false, laneBreak = false, hasLaneEstimate = false;
            NodeEdit largest = null;
            for (int i = 0; i < route.Count; i++)
            {
                var edge = route[i];
                Entity from = nodes[i], to = nodes[i + 1];
                run += edge.run;
                float toY = endY;
                if (i + 1 < route.Count)
                {
                    toY = startY + run * grade;
                    float leftBed = edge.Height(to), rightBed = route[i + 1].Height(to);
                    float3 target = EntityManager.GetComponentData<Node>(to).m_Position;
                    // NodeAlignSystem places ordinary nodes at the mean of the matching
                    // layer endpoints. Only independently positioned nodes retain an offset.
                    Layer nodeLayers = RequiredNetLayers(to);
                    bool followsBed = !EntityManager.HasComponent<Standalone>(to) &&
                        (nodeLayers & (RequiredNetLayers(edge.id) | RequiredNetLayers(route[i + 1].id))) != 0;
                    target.y = followsBed ? toY : target.y + (toY - math.lerp(leftBed, rightBed, 0.5f));
                    if (!math.isfinite(target.y))
                    {
                        detail = L("선택한 중간 노드의 목표 높이를 계산할 수 없습니다.", "Unable to calculate the target elevation for the selected intermediate node.");
                        return null;
                    }
                    var node = CaptureNode(to, edge.id, route[i + 1].id, target);
                    plan.nodes.Add(node);
                    float nodeShift = math.abs(node.after.y - node.before.y);
                    maxShift = math.max(maxShift, nodeShift);
                    if (nodeShift >= 0.001f && (largest == null || nodeShift > math.abs(largest.after.y - largest.before.y))) largest = node;
                    float seam = math.abs(leftBed - rightBed);
                    if (seam >= 0.005f) seamDetails.Add(string.Format("#{0} ({1:0.00} m)", to.Index, seam));
                }

                var old = edge.original.m_Bezier;
                bool forward = from == edge.ends.m_Start;
                var revised = Ramp(old, forward ? fromY : toY, forward ? toY : fromY);
                var shape = revised.m_Bezier;
                var delta = new float4(shape.a.y - old.a.y, shape.b.y - old.b.y, shape.c.y - old.c.y, shape.d.y - old.d.y);
                float shift = PeakGradeShift(delta);
                if (!math.all(math.isfinite(delta)) || !math.isfinite(shift) || !math.isfinite(revised.m_Length))
                {
                    detail = L("선택한 두 노드 사이의 높이 변화를 계산할 수 없습니다.", "Unable to calculate the elevation change between the selected nodes.");
                    return null;
                }
                var profile = Geometry.Measure(shape, revised.m_Length);
                centerBefore = math.max(centerBefore, edge.profile.Grade.Value);
                centerAfter = math.max(centerAfter, profile.Grade.Value);
                maxShift = math.max(maxShift, shift);
                street |= edge.street;
                steep |= profile.Grade.Value >= edge.limit;
                if (i == 0 && !GradeBoundaryFits(from, edge, profile, boundaryProfiles)) boundaryNodes.Add("#" + from.Index);
                if (i + 1 == route.Count && !GradeBoundaryFits(to, edge, profile, boundaryProfiles)) boundaryNodes.Add("#" + to.Index);
                foreach (var lane in GradeLanes(edge).Values)
                {
                    float2 predicted = lane.Measure(delta);
                    if (!math.all(math.isfinite(predicted))) continue;
                    hasLaneEstimate = true;
                    peakBefore = math.max(peakBefore, lane.before.x);
                    peakAfter = math.max(peakAfter, predicted.x);
                    steep |= predicted.x >= lane.limit;
                    laneBreak |= predicted.y >= BreakPercent;
                }
                plan.edits.Add(new Edit { entity = edge.id, before = edge.original, after = revised });
                fromY = toY;
            }

            if (maxShift < 0.001f)
            {
                detail = string.Format(L("선택한 구간은 이미 양 끝에 맞춰져 있습니다. 평균 경사는 {0:0.0}%입니다. 범위를 넓히면 다른 경사로 맞출 수 있습니다.", "The selected section already matches its endpoints. Its average grade is {0:0.0}%. Extend the selection to change the grade."), math.abs(grade * 100f));
                return null;
            }
            detail = string.Format(L("선로 {0}개({1:0.#} m)의 평균 경사 {2:0.0}%, 최대 높이 조정 {3:0.00} m.", "Average grade {2:0.0}% across {0} track sections ({1:0.#} m). Maximum elevation change {3:0.00} m."),
                route.Count, totalRun, math.abs(grade * 100f), maxShift);
            if (largest != null)
                detail += string.Format(L(" 중간 노드 #{0} 높이 {1:0.00} → {2:0.00} m.", " Intermediate node #{0} elevation {1:0.00} → {2:0.00} m."), largest.node.Index, largest.before.y, largest.after.y);
            if (seamDetails.Count > 0)
                detail += L(" 노드 ", " The trackbed steps at nodes ") + string.Join(", ", seamDetails.ToArray()) + L("의 노반 단차도 맞춥니다.", " will also be leveled.");
            detail += hasLaneEstimate ? string.Format(L(" 계산한 주행선의 최대 경사 {0:0.0}% → {1:0.0}%.", " Estimated maximum lane grade {0:0.0}% → {1:0.0}%."), peakBefore, peakAfter) :
                string.Format(L(" 중심선 최대 경사 {0:0.0}% → {1:0.0}%. 주행선 경사는 적용 후 다시 검사하세요.", " Maximum centerline grade {0:0.0}% → {1:0.0}%. Rescan after applying to measure the lane grades."), centerBefore, centerAfter);
            if (steep) detail += L(" 예상 경사가 급경사 기준 이상인 곳이 있습니다.", " Some estimated grades exceed the steep-grade threshold.");
            if (laneBreak) detail += L(" 주행선 내부에 경사 급변이 예상됩니다.", " An abrupt grade change is expected within a lane.");
            if (boundaryNodes.Count != 0) detail += L(" 끝 노드 ", " At end nodes ") + string.Join(", ", boundaryNodes.ToArray()) + L("에서 인접 선로와의 경사 차가 커집니다.", " the grade change to adjacent track will increase.");
            if (street) detail += L(" 트램이 지나는 도로 높이도 함께 바뀝니다.", " This also changes the elevation of the road carrying the tram.");
            plan.label = detail;
            return plan;
        }
    }
}
