using System.Collections.Generic;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;
using SubLane = Game.Net.SubLane;
using TrackLane = Game.Net.TrackLane;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        sealed class RouteReading
        {
            public readonly Dictionary<Entity, Curve> lanes = new Dictionary<Entity, Curve>();
            public float peak;
            public bool aboveLimit, incomplete;

            public bool SameLanes(RouteReading other)
            {
                if (other == null || incomplete != other.incomplete || lanes.Count != other.lanes.Count) return false;
                foreach (var lane in lanes)
                    if (!other.lanes.TryGetValue(lane.Key, out Curve previous) ||
                        previous.m_Length != lane.Value.m_Length || !Same(previous.m_Bezier, lane.Value.m_Bezier)) return false;
                return true;
            }
        }

        sealed class GradeResult
        {
            public Plan plan;
            public RouteReading before, lastReading;
            public readonly HashSet<Entity> owners = new HashSet<Entity>();
            public readonly Dictionary<Entity, Edit> beds = new Dictionary<Entity, Edit>();
            public float beforeSeam, nextPoll;
        }

        GradeResult manualGradeResult;

        // The game can replace generated lanes. Reread the current buffers of the
        // same source edges each time and use the scanner's own grade measurement.
        RouteReading ReadRouteTravel(Plan plan)
        {
            var reading = new RouteReading();
            foreach (var edit in plan.edits)
            {
                if (!Live<Edge>(edit.entity) || !EntityManager.HasBuffer<SubLane>(edit.entity))
                {
                    reading.incomplete = true;
                    continue;
                }
                int count = reading.lanes.Count;
                foreach (var sub in EntityManager.GetBuffer<SubLane>(edit.entity, true))
                {
                    Entity lane = sub.m_SubLane;
                    if (!Live<TrackLane>(lane) || !Live<Curve>(lane) || !Live<Lane>(lane) ||
                        !Live<PrefabRef>(lane) || OwnerOf(lane) != edit.entity || reading.lanes.ContainsKey(lane)) continue;
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab;
                    if (!Live<TrackLaneData>(prefab)) continue;
                    TrackTypes types = EntityManager.GetComponentData<TrackLaneData>(prefab).m_TrackTypes;
                    if ((types & (TrackTypes.Train | TrackTypes.Tram)) == 0) continue;
                    Curve curve = EntityManager.GetComponentData<Curve>(lane);
                    var shape = curve.m_Bezier;
                    if (!math.isfinite(curve.m_Length) || curve.m_Length <= 0f ||
                        !math.all(math.isfinite(shape.a)) || !math.all(math.isfinite(shape.b)) ||
                        !math.all(math.isfinite(shape.c)) || !math.all(math.isfinite(shape.d)))
                    {
                        reading.incomplete = true;
                        continue;
                    }
                    reading.lanes.Add(lane, curve);
                    float peak = Geometry.Measure(shape, curve.m_Length).Grade.Value;
                    reading.peak = math.max(reading.peak, peak);
                    reading.aboveLimit |= peak >= ((types & TrackTypes.Train) != 0 ? 5f : 8f);
                }
                if (count == reading.lanes.Count) reading.incomplete = true;
            }
            return reading;
        }

        float BedY(Edit bed, Entity node)
        {
            var shape = EntityManager.GetComponentData<Curve>(bed.entity).m_Bezier;
            return node == bed.start ? shape.a.y : shape.d.y;
        }

        float ReadRouteSeam(GradeResult result)
        {
            float gap = 0f;
            foreach (NodeEdit node in result.plan.nodes)
            {
                float left = BedY(result.beds[node.left], node.node);
                float right = BedY(result.beds[node.right], node.node);
                gap = math.max(gap, math.abs(left - right));
            }
            return gap;
        }

        void StartManualGradeResult(Plan plan)
        {
            var result = new GradeResult { plan = plan, before = ReadRouteTravel(plan) };
            foreach (Edit edit in plan.edits)
            {
                TrackRebuild(result.owners, edit);
                result.beds.Add(edit.entity, edit);
            }
            result.beforeSeam = ReadRouteSeam(result);
            manualGradeResult = result;
        }

        void ClearManualGradeResult()
        {
            manualGradeResult = null;
        }

        bool SameGradeRoute(Plan plan)
        {
            foreach (Edit edit in plan.edits)
            {
                if (!Live<Edge>(edit.entity) || !Live<Curve>(edit.entity) ||
                    !Live<Node>(edit.start) || !Live<Node>(edit.end)) return false;
                var edge = EntityManager.GetComponentData<Edge>(edit.entity);
                if (edge.m_Start != edit.start || edge.m_End != edit.end) return false;
            }
            return true;
        }

        string ReadRouteHeightResult(GradeResult result)
        {
            var plan = result.plan;
            bool matched = true;
            foreach (Edit edit in plan.edits)
                matched &= Same(EntityManager.GetComponentData<Curve>(edit.entity).m_Bezier, edit.after.m_Bezier);
            foreach (var anchor in plan.anchors)
                matched &= Live<Node>(anchor.Key) && Near(EntityManager.GetComponentData<Node>(anchor.Key).m_Position, anchor.Value);
            NodeEdit show = null;
            float shownY = 0f, largestShift = 0f, largestError = 0f;
            foreach (NodeEdit node in plan.nodes)
            {
                float y = EntityManager.GetComponentData<Node>(node.node).m_Position.y;
                float shift = math.abs(node.after.y - node.before.y), error = math.abs(y - node.after.y);
                matched &= error < 0.001f;
                if (show == null || error >= 0.001f && error > largestError || largestError < 0.001f && shift > largestShift)
                {
                    show = node;
                    shownY = y;
                    largestError = error;
                    largestShift = shift;
                }
            }
            string message = matched ? L("선택 구간의 노반 높이가 목표와 일치합니다.", "The selected trackbed elevations match the target.") : L("선택 구간의 현재 높이 또는 형상이 목표와 다릅니다.", "The selected track elevations or geometry differ from the target.");
            if (show != null && (largestShift >= 0.001f || largestError >= 0.001f))
                message += string.Format(L(" 노드 #{0} {1:0.00} → {2:0.00} m (목표 {3:0.00} m).", " Node #{0} {1:0.00} → {2:0.00} m (target {3:0.00} m)."),
                    show.node.Index, show.before.y, shownY, show.after.y);
            else
            {
                float before = 0f, after = 0f;
                foreach (Edit edit in plan.edits)
                {
                    var curve = EntityManager.GetComponentData<Curve>(edit.entity);
                    before = math.max(before, Geometry.Measure(edit.before.m_Bezier, edit.before.m_Length).Grade.Value);
                    after = math.max(after, Geometry.Measure(curve.m_Bezier, curve.m_Length).Grade.Value);
                }
                message += string.Format(L(" 중심선 최대 경사 {0:0.0}% → {1:0.0}%.", " Maximum centerline grade {0:0.0}% → {1:0.0}%."), before, after);
            }
            float seam = ReadRouteSeam(result);
            if (result.beforeSeam >= 0.005f || seam >= 0.005f)
                message += string.Format(L(" 노반 최대 단차 {0:0.00} → {1:0.00} m.", " Maximum trackbed step {0:0.00} → {1:0.00} m."), result.beforeSeam, seam);
            return message;
        }

        string ManualGradeAppliedMessage(Plan plan)
        {
            if (manualGradeResult == null || manualGradeResult.plan != plan) return L("선로 높이를 기록했습니다.", "Track elevations were set.");
            return ReadRouteHeightResult(manualGradeResult) + L(" 게임이 주행선을 갱신하면 실제 경사를 표시합니다.", " Measured grades will appear once the game rebuilds the lanes.");
        }

        void FinishManualGradeResult(string message)
        {
            repairMessage = message;
            ClearManualGradeResult();
            if (!ManualGradeActive) requested = true;
        }

        void UpdateManualGradeResult()
        {
            var result = manualGradeResult;
            if (result == null) return;
            if (last != result.plan) { ClearManualGradeResult(); return; }
            float now = UnityEngine.Time.unscaledTime;
            if (now < result.nextPoll) return;
            result.nextPoll = now + 0.35f;
            if (!SameGradeRoute(result.plan))
            {
                FinishManualGradeResult(L("선택했던 선로나 노드가 바뀌어 적용 결과를 비교할 수 없습니다.", "The selected tracks or nodes changed and the results cannot be compared."));
                return;
            }
            foreach (Entity owner in result.owners)
                if (Live<Updated>(owner)) { result.lastReading = null; return; }
            RouteReading current = ReadRouteTravel(result.plan);
            foreach (Entity lane in current.lanes.Keys)
                if (Live<Updated>(lane)) { result.lastReading = null; return; }
            // Geometry and lane generation can finish on different updates.
            if (!current.SameLanes(result.lastReading)) { result.lastReading = current; return; }

            string message = ReadRouteHeightResult(result);
            if (current.incomplete) message += L(" 선택 구간 전체의 주행선을 측정할 수 없습니다.", " Some selected lanes could not be measured.");
            else
            {
                if (result.before.incomplete)
                    message += string.Format(L(" 적용 후 주행선 실측 최대 경사 {0:0.0}%.", " Measured maximum lane grade after repair: {0:0.0}%."), current.peak);
                else
                    message += string.Format(L(" 주행선 실측 최대 경사 {0:0.0}% → {1:0.0}%.", " Measured maximum lane grade {0:0.0}% → {1:0.0}%."), result.before.peak, current.peak);
                if (current.aboveLimit) message += L(" 급경사 기준 이상인 주행선이 남아 있습니다.", " Some lanes remain above the steep-grade threshold.");
            }
            FinishManualGradeResult(message);
        }
    }
}
