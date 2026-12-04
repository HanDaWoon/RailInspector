using Colossal.Mathematics;
using Game.Net;
using Unity.Entities;
using Unity.Mathematics;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        const float BendEnvelope = 2f;
        static readonly float[] HandleScales = { 0.7f, 0.85f, 1f, 1.2f, 1.5f, 2f };

        bool Dedicated(Entity edge)
        {
            if (!RailEdge(edge) || EntityManager.HasComponent<Game.Net.Road>(edge))
                return false;
            if (EntityManager.HasBuffer<ConnectedNode>(edge) && EntityManager.GetBuffer<ConnectedNode>(edge, true).Length > 0)
                return false;
            var lanes = EntityManager.GetBuffer<Game.Net.SubLane>(edge, true);
            foreach (var sub in lanes)
            {
                if (!Live<Game.Net.TrackLane>(sub.m_SubLane))
                    continue;
                var flags = EntityManager.GetComponentData<Game.Net.TrackLane>(sub.m_SubLane).m_Flags;
                if ((flags & (TrackLaneFlags.Station | TrackLaneFlags.LevelCrossing | TrackLaneFlags.Switch | TrackLaneFlags.DoubleSwitch)) != 0)
                    return false;
            }

            return true;
        }

        // The displacement of a cubic is a weighted sum of its control-point
        // displacements. With fixed endpoints the two interior weights sum to <= 0.75.
        internal static float Excursion(Bezier4x3 before, Bezier4x3 after)
        {
            return 0.75f * math.max(math.distance(before.b.xz, after.b.xz), math.distance(before.c.xz, after.c.xz));
        }

        internal static Curve EaseBend(Curve original)
        {
            var src = original.m_Bezier;
            var best = original;
            float minPeak = Geometry.Measure(src, original.m_Length).Curvature.Value;
            float maxBend = NetUtils.CalculateCurviness(original, 0f);
            float bestPeak = minPeak;
            // Scale only along the existing 3D tangents so the adjacent tracks
            // retain their endpoint directions, including their longitudinal grade.
            foreach (float a in HandleScales)
                foreach (float b in HandleScales)
                {
                    var curve = src;
                    curve.b = src.a + (src.b - src.a) * a;
                    curve.c = src.d + (src.c - src.d) * b;
                    float travel = Excursion(src, curve);
                    if (travel > BendEnvelope)
                    {
                        curve.b = math.lerp(src.b, curve.b, BendEnvelope / travel);
                        curve.c = math.lerp(src.c, curve.c, BendEnvelope / travel);
                    }

                    var candidate = WithShape(curve);
                    float peak = Geometry.Measure(curve, candidate.m_Length).Curvature.Value;
                    if (peak < bestPeak && NetUtils.CalculateCurviness(candidate, 0f) <= maxBend)
                    {
                        best = candidate;
                        bestPeak = peak;
                    }
                }

            return bestPeak <= minPeak * 0.95f ? best : original;
        }

        Plan PlanBend(Finding row, out string reason)
        {
            if (row.junction && (Live<NodeLane>(row.entity) || Live<NodeLane>(row.neighbor)))
            {
                // Moving the parent tracks would also change the through route.
                reason = L("게임이 노드 안에 생성한 분기 경로입니다. 이 경로만 완만하게 만들려면 연결 선형을 직접 조정하세요.", "This branching lane was generated inside a node. Edit its connecting tracks to ease the curve.");
                return null;
            }
            reason = L("현재 선로 폭 주변에서 곡선을 완화할 수 없습니다. 곡선 반경을 수동으로 넓혀 주세요.", "The curve cannot be eased within the current track width. Increase the curve radius manually.");
            var owner = OwnerOf(row.entity);
            var other = OwnerOf(row.neighbor);
            if (Live<Edge>(owner) && row.neighbor == Entity.Null)
            {
                if (!Dedicated(owner))
                    return null;
                var before = EntityManager.GetComponentData<Curve>(owner);
                Curve after = EaseBend(before);
                if (Same(before.m_Bezier, after.m_Bezier))
                    return null;
                var plan = new Plan();
                plan.edits.Add(new Edit { entity = owner, before = before, after = after });
                plan.label = string.Format(L("전용 선로의 양 끝을 고정하고 급커브를 완화합니다. 수평 이동 최대 {0:0.00} m.", "Ease the curve on dedicated track while keeping both endpoints fixed. Maximum lateral movement {0:0.00} m."), Excursion(before.m_Bezier, after.m_Bezier));
                return plan;
            }

            Entity node = Live<Node>(owner) ? owner : Live<Node>(other) ? other : Entity.Null;
            if (node == Entity.Null && Live<Edge>(owner) && Live<Edge>(other))
            {
                var a = EntityManager.GetComponentData<Edge>(owner);
                var b = EntityManager.GetComponentData<Edge>(other);
                if (a.m_Start == b.m_Start || a.m_Start == b.m_End)
                    node = a.m_Start;
                else if (a.m_End == b.m_Start || a.m_End == b.m_End)
                    node = a.m_End;
            }

            if (!Live<Node>(node) || !Movable(node) || !EntityManager.HasBuffer<ConnectedEdge>(node))
                return null;
            var links = EntityManager.GetBuffer<ConnectedEdge>(node, true);
            if (links.Length != 2)
                return null;
            Entity left = links[0].m_Edge, right = links[1].m_Edge;
            if (left == right || !Dedicated(left) || !Dedicated(right))
                return null;
            var p = new Plan();
            p.nodes.Add(CaptureNode(node, left, right, EntityManager.GetComponentData<Node>(node).m_Position));
            var shapes = new Bezier4x3[2];
            var starts = new bool[2];
            var dirs = new float2[2];
            float maxOriginal = 0f;
            foreach (Entity e in new[] { left, right })
            {
                int i = p.edits.Count;
                var edge = EntityManager.GetComponentData<Edge>(e);
                if ((edge.m_Start == node) == (edge.m_End == node))
                    return null;
                starts[i] = edge.m_Start == node;
                var curve = EntityManager.GetComponentData<Curve>(e);
                var s = shapes[i] = curve.m_Bezier;
                dirs[i] = starts[i] ? s.b.xz - s.a.xz : s.c.xz - s.d.xz;
                if (math.lengthsq(dirs[i]) < 0.01f)
                    return null;
                maxOriginal = math.max(maxOriginal, Geometry.Measure(s, curve.m_Length).Curvature.Value);
                p.edits.Add(new Edit { entity = e, before = curve });
            }

            float angle = Geometry.Angle(-dirs[0], dirs[1]);
            if (math.degrees(angle) < 5f)
                return null;
            float2 tangent = math.normalizesafe(math.normalize(dirs[0]) - math.normalize(dirs[1]));
            if (math.lengthsq(tangent) < 0.5f)
                return null;
            float maxTravel = 0f;
            for (int i = 0; i < 2; i++)
            {
                var s = shapes[i];
                float2 target = tangent * (i == 0 ? 1f : -1f) * math.length(dirs[i]);
                float2 delta = target - dirs[i];
                delta *= math.min(1f, BendEnvelope / (0.75f * math.max(0.0001f, math.length(delta))));
                if (starts[i])
                    s.b.xz += delta;
                else
                    s.c.xz += delta;
                p.edits[i].after = WithShape(s);
                dirs[i] += delta;
                maxTravel = math.max(maxTravel, Excursion(shapes[i], s));
            }

            float newAngle = Geometry.Angle(-dirs[0], dirs[1]);
            if (newAngle > angle * 0.95f)
                return null;
            // Compare the junction and both adjoining curves over the same sampling span.
            float oldPeak = math.max(maxOriginal, angle / 4f), newPeak = newAngle / 4f;
            foreach (var e in p.edits)
                newPeak = math.max(newPeak, Geometry.Measure(e.after.m_Bezier, e.after.m_Length).Curvature.Value);
            if (newPeak > oldPeak * 0.95f)
                return null;
            p.label = string.Format(L("전용 선로 접속각 {0:0}° → {1:0}°. 연결점을 고정하며 수평 이동은 최대 {2:0.00} m입니다.", "Dedicated track connection angle {0:0}° to {1:0}°. The endpoints stay fixed and lateral movement is at most {2:0.00} m."), math.degrees(angle), math.degrees(newAngle), maxTravel);
            return p;
        }
    }
}
