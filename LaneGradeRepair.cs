using Colossal.Mathematics;
using Game.Net;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;
using CarLane = Game.Net.CarLane;
using PathNode = Game.Pathfind.PathNode;
using SubLane = Game.Net.SubLane;
using TrackLane = Game.Net.TrackLane;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        const float LaneGradeShiftLimit = 0.5f;

        // Fit only the two interior heights. Offset the source profile by the lane's
        // existing endpoint offsets so both the running surface and its joins stay put.
        static float LateralOffset(Bezier4x3 source, float t, float2 point)
        {
            float2 dir = math.normalizesafe(MathUtils.Tangent(source, t).xz);
            float2 delta = point - MathUtils.Position(source, t).xz;
            return dir.x * delta.y - dir.y * delta.x;
        }

        static bool FitLaneGrade(Curve lane, Curve source, out Curve fitted, out float shift, float verticalAllowance = 2f, float lateralAllowance = 6f)
        {
            fitted = lane;
            shift = 0f;
            var original = lane.m_Bezier;
            var center = source.m_Bezier;
            MathUtils.Distance(center.xz, original.a.xz, out float start);
            MathUtils.Distance(center.xz, original.d.xz, out float end);
            float span = end - start;
            if (!math.isfinite(span) || math.abs(span) < 0.001f) return false;
            float startOffset = original.a.y - MathUtils.Position(center, start).y;
            float endOffset = original.d.y - MathUtils.Position(center, end).y;
            float startSide = LateralOffset(center, start, original.a.xz), endSide = LateralOffset(center, end, original.d.xz);
            if (math.max(math.abs(startOffset), math.abs(endOffset)) > verticalAllowance ||
                math.max(math.abs(startSide), math.abs(endSide)) > lateralAllowance) return false;
            const int samples = 16;
            var differences = new float[samples];
            float bb = 0f, bc = 0f, cc = 0f, by = 0f, cy = 0f, previous = 0f;
            for (int i = 1; i < samples; i++)
            {
                float t = i / (float)samples, u = 1f - t;
                float3 point = MathUtils.Position(original, t);
                MathUtils.Distance(center.xz, point.xz, out float at);
                float progress = (at - start) / span;
                float2 heading = math.normalizesafe(MathUtils.Tangent(original, t).xz);
                float2 sourceHeading = math.normalizesafe(MathUtils.Tangent(center, at).xz) * math.sign(span);
                if (!math.isfinite(progress) || progress <= previous || progress >= 1f || math.dot(heading, sourceHeading) < 0.9f)
                    return false;
                float side = LateralOffset(center, at, point.xz);
                if (math.abs(side) > lateralAllowance || math.abs(side - math.lerp(startSide, endSide, progress)) > 0.5f)
                    return false;
                previous = progress;
                float target = MathUtils.Position(center, at).y + math.lerp(startOffset, endOffset, progress);
                float error = differences[i] = target - point.y;
                float b = 3f * u * u * t, c = 3f * u * t * t;
                bb += b * b; bc += b * c; cc += c * c;
                by += b * error; cy += c * error;
            }
            float det = bb * cc - bc * bc;
            float db = (cc * by - bc * cy) / det, dc = (bb * cy - bc * by) / det;
            shift = PeakGradeShift(new float4(0f, db, dc, 0f));
            if (!math.isfinite(shift) || shift < 0.001f || shift > LaneGradeShiftLimit) return false;
            for (int i = 1; i < samples; i++)
            {
                float t = i / (float)samples, u = 1f - t;
                float delta = 3f * u * t * (u * db + t * dc);
                if (math.abs(differences[i] - delta) > math.abs(differences[i]) + 0.001f) return false;
            }
            original.b.y += db;
            original.c.y += dc;
            fitted = WithShape(original);
            return true;
        }

        bool OrdinaryGradeNode(Entity node)
        {
            if (!Live<Node>(node) || !Movable(node) || !EntityManager.HasBuffer<ConnectedEdge>(node)) return false;
            int degree = EntityManager.GetBuffer<ConnectedEdge>(node, true).Length;
            return degree == 1 || degree == 2;
        }

        static bool SeamOrBreak(float3 point, float3 otherPoint, float3 before, float3 after, float3 outside)
        {
            return math.distance(point.xz, otherPoint.xz) >= StepMeters || math.abs(point.y - otherPoint.y) >= StepMeters ||
                WorseBreak(before, after, outside);
        }

        bool LaneGradeBoundary(Entity lane, PathNode key, float3 point, float3 before, float3 after)
        {
            foreach (Entity neighbor in LanesAt(key))
            {
                if (neighbor == lane || !Live<Curve>(neighbor) || !Live<Game.Net.Lane>(neighbor)) continue;
                var ends = EntityManager.GetComponentData<Game.Net.Lane>(neighbor);
                var curve = EntityManager.GetComponentData<Curve>(neighbor);
                var other = Geometry.Measure(curve.m_Bezier, curve.m_Length);
                if ((ends.m_StartNode.Equals(key) && SeamOrBreak(point, curve.m_Bezier.a, before, after, other.StartDirection)) ||
                    (ends.m_EndNode.Equals(key) && SeamOrBreak(point, curve.m_Bezier.d, before, after, other.EndDirection))) return false;
            }
            return true;
        }

        Plan PlanLaneGrade(Finding row, out string reason)
        {
            reason = null;
            Entity lane = row.entity, owner = OwnerOf(lane);
            if (!row.review || !IsGradeFinding(row.kind) || row.junction || row.neighbor != Entity.Null ||
                !Live<EdgeLane>(lane) || !Live<TrackLane>(lane) || !Live<Game.Net.Lane>(lane) ||
                !Live<PrefabRef>(lane) || !Live<Curve>(lane) || EntityManager.HasComponent<Fixed>(lane) ||
                IsBuildingTrack(lane) || !Dedicated(owner)) return null;
            var ends = EntityManager.GetComponentData<Edge>(owner);
            if (ends.m_Start == ends.m_End || !OrdinaryGradeNode(ends.m_Start) || !OrdinaryGradeNode(ends.m_End)) return null;
            const TrackLaneFlags special = TrackLaneFlags.DiamondCrossing | TrackLaneFlags.CrossingTraffic | TrackLaneFlags.MergingTraffic;
            foreach (var sub in EntityManager.GetBuffer<SubLane>(owner, true))
            {
                Entity other = sub.m_SubLane;
                if (Live<CarLane>(other) || (Live<TrackLane>(other) &&
                    (EntityManager.GetComponentData<TrackLane>(other).m_Flags & special) != 0)) return null;
            }
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab;
            if (!Live<TrackLaneData>(prefab) || !Live<NetLaneData>(prefab)) return null;
            var types = EntityManager.GetComponentData<TrackLaneData>(prefab).m_TrackTypes;
            if (types != TrackTypes.Train && types != TrackTypes.Tram) return null;
            var topology = EntityManager.GetComponentData<Game.Net.Lane>(lane);
            if (topology.m_StartNode.Equals(topology.m_EndNode)) return null;
            Curve original = EntityManager.GetComponentData<Curve>(lane);
            bool steep = row.kind == "급경사";
            float gradeLimit = types == TrackTypes.Train ? 5f : 8f;
            float threshold = steep ? gradeLimit : BreakPercent;
            Profile before = Geometry.Measure(original.m_Bezier, original.m_Length);
            float oldValue = GradeMetric(steep, before);
            if (!math.isfinite(oldValue) || oldValue < threshold) return null;
            float verticalAllowance = 2f, lateralAllowance = 6f;
            if (Live<Composition>(owner))
            {
                Entity composition = EntityManager.GetComponentData<Composition>(owner).m_Edge;
                if (Live<NetCompositionData>(composition))
                    lateralAllowance = EntityManager.GetComponentData<NetCompositionData>(composition).m_Width * 0.5f + 0.25f;
                if (EntityManager.HasBuffer<NetCompositionLane>(composition))
                    foreach (var item in EntityManager.GetBuffer<NetCompositionLane>(composition, true))
                        if (item.m_Lane == prefab) verticalAllowance = math.max(verticalAllowance, math.abs(item.m_Position.y) + 2f);
            }
            float mean = math.abs(original.m_Bezier.d.y - original.m_Bezier.a.y) * 100f / math.max(0.01f, Run(original.m_Bezier));
            reason = steep && mean >= threshold
                ? string.Format(L("주행선 최대 경사 {0:0.0}%, 양 끝을 고정한 평균 경사 {1:0.0}%입니다. {2:0.#}% 미만으로 낮추려면 선로를 늘리거나 끝 노드 높이를 조정하세요.", "Maximum lane grade {0:0.0}%, average grade with fixed ends {1:0.0}%. Extend the track or move an end node to bring it below {2:0.#}%."), oldValue, mean, threshold)
                : string.Format(L("주행선의 {0}가 {1:0.0}{2}입니다. 양 끝을 고정하고 노반에 맞춰 개선할 수 있는 형상을 찾지 못했습니다.", "Lane {0}: {1:0.0}{2}. No improvement can match the trackbed with both ends fixed."), steep ? L("최대 경사", "Maximum grade") : L("경사 차", "Grade change"), oldValue, steep ? "%" : "%p");
            if (!FitLaneGrade(original, EntityManager.GetComponentData<Curve>(owner), out Curve next, out float shift, verticalAllowance, lateralAllowance))
            {
                if (shift > LaneGradeShiftLimit) reason = string.Format(L("노반에 맞추려면 주행선을 최대 {0:0.00} m 움직여야 합니다. 주행선 자동 수정 한도는 {1:0.00} m입니다.", "Matching the trackbed requires moving the lane by up to {0:0.00} m. The automatic repair limit is {1:0.00} m."), shift, LaneGradeShiftLimit);
                return null;
            }
            Profile after = Geometry.Measure(next.m_Bezier, next.m_Length);
            float newValue = GradeMetric(steep, after);
            if (!math.isfinite(newValue) || newValue > oldValue - 0.05f ||
                (after.Grade.Value >= gradeLimit && after.Grade.Value > before.Grade.Value + 0.02f) ||
                (after.GradeChange.Value >= BreakPercent && after.GradeChange.Value > before.GradeChange.Value + 0.02f)) return null;
            if (!LaneGradeBoundary(lane, topology.m_StartNode, original.m_Bezier.a, before.StartDirection, after.StartDirection) ||
                !LaneGradeBoundary(lane, topology.m_EndNode, original.m_Bezier.d, before.EndDirection, after.EndDirection))
            {
                reason = L("인접 주행선의 연결 위치가 다르거나, 보정하면 연결부의 경사 차가 검토 기준 이상으로 커집니다.", "Adjacent lanes connect at different points or the repair would push the grade change over the threshold.");
                return null;
            }

            var plan = new Plan();
            reason = null;
            plan.edits.Add(new Edit { entity = lane, owner = owner, prefab = prefab, topology = topology, before = original, after = next });
            plan.label = string.Format(L("양 끝 높이를 고정하고 주행선을 노반 경사에 맞춥니다. {0} {1:0.0}{3} → {2:0.0}{3}. 주행선 최대 높이 조정 {4:0.00} m.{5}", "Fit the lane to the trackbed grade with both ends fixed. {0} {1:0.0}{3} → {2:0.0}{3}. Maximum elevation change {4:0.00} m.{5}"),
                steep ? L("최대 경사", "Maximum grade") : L("경사 차", "Grade change"), oldValue, newValue, steep ? "%" : "%p", shift,
                newValue >= threshold ? L(" 수정 뒤에도 검토 기준을 넘습니다.", " The result will still exceed the review threshold.") : "");
            return plan;
        }
    }
}
