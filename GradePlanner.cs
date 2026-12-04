using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Net;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;
using TrackLane = Game.Net.TrackLane;
using SubLane = Game.Net.SubLane;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        const int MaxGradeEdges = 12;
        const float MaxGradeShift = 12f;

        sealed class GradeEdge
        {
            public Entity id;
            public Edge ends;
            public Curve original;
            public Profile profile;
            public float run, limit;
            public bool street;
            public Dictionary<Entity, GradeProjection> lanes;

            public Entity Other(Entity node) { return node == ends.m_Start ? ends.m_End : ends.m_Start; }
            public float Height(Entity node) { return node == ends.m_Start ? original.m_Bezier.a.y : original.m_Bezier.d.y; }
            public float3 Away(Entity node, Profile p) { return node == ends.m_Start ? p.StartDirection : p.EndDirection; }
        }

        GradeEdge ReadGradeEdge(Entity id, TrackTypes required)
        {
            if (!RailEdge(id) || (EntityManager.HasBuffer<ConnectedNode>(id) && EntityManager.GetBuffer<ConnectedNode>(id, true).Length != 0))
                return null;
            Edge ends = EntityManager.GetComponentData<Edge>(id);
            if (!Live<Node>(ends.m_Start) || !Live<Node>(ends.m_End) || ends.m_Start == ends.m_End) return null;
            TrackTypes types = TrackTypes.None;
            foreach (var sub in EntityManager.GetBuffer<SubLane>(id, true))
            {
                Entity lane = sub.m_SubLane;
                if (!Live<TrackLane>(lane)) continue;
                var flags = EntityManager.GetComponentData<TrackLane>(lane).m_Flags;
                if ((flags & (TrackLaneFlags.Station | TrackLaneFlags.LevelCrossing)) != 0) return null;
                if (!Live<PrefabRef>(lane)) continue;
                Entity prefab = EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab;
                if (Live<TrackLaneData>(prefab)) types |= EntityManager.GetComponentData<TrackLaneData>(prefab).m_TrackTypes;
            }
            if ((types & required) == 0) return null;
            Curve original = EntityManager.GetComponentData<Curve>(id);
            float run = Run(original.m_Bezier);
            if (!math.isfinite(run) || run < 0.1f) return null;
            return new GradeEdge { id = id, ends = ends, original = original, run = run,
                limit = (types & TrackTypes.Train) != 0 ? 5f : 8f, street = EntityManager.HasComponent<Game.Net.Road>(id),
                profile = Geometry.Measure(original.m_Bezier, original.m_Length) };
        }

        // Each list of edges is bracketed by its nodes. A fixed or branching node can
        // anchor a ramp, but changing its height would also move another network.
        void ExtendGradeRoute(List<GradeEdge> edges, List<Entity> nodes, TrackTypes types, bool left)
        {
            for (int i = 1; i < MaxGradeEdges; i++)
            {
                Entity node = left ? nodes[0] : nodes[nodes.Count - 1];
                GradeEdge inside = left ? edges[0] : edges[edges.Count - 1];
                if (!Movable(node) || !EntityManager.HasBuffer<ConnectedEdge>(node)) break;
                var connected = EntityManager.GetBuffer<ConnectedEdge>(node, true);
                if (connected.Length != 2) break;
                Entity a = connected[0].m_Edge, b = connected[1].m_Edge;
                if (a == b || (a != inside.id && b != inside.id)) break;
                var next = ReadGradeEdge(a == inside.id ? b : a, types);
                if (next == null || (next.ends.m_Start != node && next.ends.m_End != node)) break;
                Entity outer = next.Other(node);
                if (nodes.Contains(outer) || math.abs(next.Height(node) - inside.Height(node)) > 0.05f ||
                    !Geometry.ThroughJoint(next.Away(node, next.profile), inside.Away(node, inside.profile))) break;
                if (left) { edges.Insert(0, next); nodes.Insert(0, outer); }
                else { edges.Add(next); nodes.Add(outer); }
            }
        }

        Entity CommonGradeNode(Edge a, Edge b, float3 position)
        {
            bool start = a.m_Start == b.m_Start || a.m_Start == b.m_End;
            bool end = a.m_End == b.m_Start || a.m_End == b.m_End;
            if (start && end && Live<Node>(a.m_Start) && Live<Node>(a.m_End))
                return math.distancesq(EntityManager.GetComponentData<Node>(a.m_Start).m_Position, position) <
                    math.distancesq(EntityManager.GetComponentData<Node>(a.m_End).m_Position, position) ? a.m_Start : a.m_End;
            return start ? a.m_Start : end ? a.m_End : Entity.Null;
        }

        // Cache sampled directions, since the same anchor can border several candidate windows.
        bool GradeBoundaryFits(Entity anchor, GradeEdge inside, Profile after, Dictionary<Entity, Profile> profiles)
        {
            if (!EntityManager.HasBuffer<ConnectedEdge>(anchor)) return false;
            float3 oldAway = inside.Away(anchor, inside.profile), newAway = inside.Away(anchor, after);
            foreach (var link in EntityManager.GetBuffer<ConnectedEdge>(anchor, true))
            {
                Entity other = link.m_Edge;
                if (other == inside.id || !Live<Edge>(other) || !Live<Curve>(other)) continue;
                var ends = EntityManager.GetComponentData<Edge>(other);
                if (!profiles.TryGetValue(other, out Profile p))
                {
                    Curve curve = EntityManager.GetComponentData<Curve>(other);
                    p = Geometry.Measure(curve.m_Bezier, curve.m_Length);
                    profiles.Add(other, p);
                }
                if (ends.m_Start == anchor && WorseBreak(oldAway, newAway, p.StartDirection)) return false;
                if (ends.m_End == anchor && WorseBreak(oldAway, newAway, p.EndDirection)) return false;
            }
            return true;
        }

        static bool WorseBreak(float3 before, float3 after, float3 outside)
        {
            if (!Geometry.ThroughJoint(after, outside)) return false;
            float oldBreak = math.abs(Geometry.Grade(before) + Geometry.Grade(outside));
            float newBreak = math.abs(Geometry.Grade(after) + Geometry.Grade(outside));
            return newBreak >= BreakPercent && (oldBreak < BreakPercent || newBreak > oldBreak + 0.02f);
        }

        static float GradeMetric(bool steep, Profile p) { return steep ? p.Grade.Value : p.GradeChange.Value; }
        // The travel lane can occupy only part of the source edge or run in reverse.
        // Measure the same horizontal spans as the scanner, and retain the lane's
        // existing vertical offset from its source at each longitudinal position.
        sealed class GradeProjection
        {
            public struct Span
            {
                public float rise, run;
                public float4 weightDelta;
            }
            public Span[] spans;
            public float2 before;
            public float limit;

            public float2 Measure(float4 edgeShift)
            {
                float2 result = 0f;
                float previous = 0f;
                for (int i = 0; i < spans.Length; i++)
                {
                    var span = spans[i];
                    float grade = 100f * (span.rise + math.dot(span.weightDelta, edgeShift)) / span.run;
                    result.x = math.max(result.x, math.abs(grade));
                    if (i > 0) result.y = math.max(result.y, math.abs(grade - previous));
                    previous = grade;
                }
                return result;
            }
        }

        static float4 GradeWeights(float t)
        {
            float u = 1f - t;
            return new float4(u * u * u, 3f * u * u * t, 3f * u * t * t, t * t * t);
        }

        GradeProjection ProjectGradeLane(Entity lane, GradeEdge edge)
        {
            if (!Live<Curve>(lane) || !Live<TrackLane>(lane) || OwnerOf(lane) != edge.id) return null;
            var curve = EntityManager.GetComponentData<Curve>(lane);
            int steps = math.clamp((int)math.ceil(curve.m_Length / 4f), 4, 512);
            var spans = new List<GradeProjection.Span>(steps);
            var center = edge.original.m_Bezier.xz;
            float2 range = Live<EdgeLane>(lane) ? EntityManager.GetComponentData<EdgeLane>(lane).m_EdgeDelta : default(float2);
            bool useRange = math.all(math.isfinite(range)) && range.x >= 0f && range.x <= 1f &&
                range.y >= 0f && range.y <= 1f && math.abs(range.y - range.x) > 0.001f;
            // A nearly straight parallel lane may be trimmed by end-node geometry.
            // Use the declared range only when all longitudinal stations agree with XZ.
            var points = new float3[steps + 1];
            var stations = new float[steps + 1];
            for (int i = 0; i <= steps; i++)
            {
                float t = i / (float)steps;
                points[i] = MathUtils.Position(curve.m_Bezier, t);
                MathUtils.Distance(center, points[i].xz, out stations[i]);
                if (!math.isfinite(stations[i])) return null;
                if (math.abs(math.lerp(range.x, range.y, t) - stations[i]) * edge.run > 0.5f) useRange = false;
            }
            float direction = math.sign(stations[steps] - stations[0]);
            if (math.abs(stations[steps] - stations[0]) < 0.001f) return null;
            float3 previous = points[0];
            float previousT = useRange ? range.x : stations[0];
            float4 previousWeights = GradeWeights(previousT);
            for (int i = 1; i <= steps; i++)
            {
                float3 delta = points[i] - previous;
                if (math.lengthsq(delta) < 0.000001f) continue;
                float station = useRange ? math.lerp(range.x, range.y, i / (float)steps) : stations[i];
                if ((station - previousT) * direction < -0.001f) return null;
                float4 weights = GradeWeights(station);
                spans.Add(new GradeProjection.Span { run = math.max(0.01f, math.length(delta.xz)), rise = delta.y,
                    weightDelta = weights - previousWeights });
                previous = points[i];
                previousT = station;
                previousWeights = weights;
            }
            if (spans.Count == 0) return null;
            float limit = edge.limit;
            if (Live<PrefabRef>(lane))
            {
                Entity prefab = EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab;
                if (Live<TrackLaneData>(prefab))
                {
                    TrackTypes type = EntityManager.GetComponentData<TrackLaneData>(prefab).m_TrackTypes;
                    if ((type & (TrackTypes.Train | TrackTypes.Tram)) == 0) return null;
                    limit = (type & TrackTypes.Train) != 0 ? 5f : 8f;
                }
            }
            var projection = new GradeProjection { spans = spans.ToArray(), limit = limit };
            projection.before = projection.Measure(default(float4));
            return projection;
        }

        Dictionary<Entity, GradeProjection> GradeLanes(GradeEdge edge)
        {
            if (edge.lanes != null) return edge.lanes;
            edge.lanes = new Dictionary<Entity, GradeProjection>();
            foreach (var sub in EntityManager.GetBuffer<SubLane>(edge.id, true))
            {
                Entity lane = sub.m_SubLane;
                var projection = ProjectGradeLane(lane, edge);
                if (projection != null) edge.lanes[lane] = projection;
            }
            return edge.lanes;
        }

        static float JointMetric(bool steep, float3 a, float3 b)
        {
            float first = Geometry.Grade(a), second = Geometry.Grade(b);
            return steep ? math.max(math.abs(first), math.abs(second)) : math.abs(first + second);
        }

        // For fixed XZ coordinates, the physical height correction is a scalar cubic.
        // Its extrema are the endpoints and the real roots of its quadratic derivative.
        static float PeakGradeShift(float4 d)
        {
            double a = -d.x + 3.0 * d.y - 3.0 * d.z + d.w;
            double b = 2.0 * (d.x - 2.0 * d.y + d.z);
            double c = (double)d.y - d.x;
            float peak = math.max(math.abs(d.x), math.abs(d.w));
            if (System.Math.Abs(a) < 1e-9)
                return System.Math.Abs(b) < 1e-9 ? peak : math.max(peak, GradeShiftAt(d, -c / b));
            double discriminant = b * b - 4.0 * a * c;
            if (discriminant < 0.0) return peak;
            double root = System.Math.Sqrt(discriminant);
            return math.max(peak, math.max(GradeShiftAt(d, (-b + root) / (2.0 * a)), GradeShiftAt(d, (-b - root) / (2.0 * a))));
        }

        static float GradeShiftAt(float4 d, double t)
        {
            if (t <= 0.0 || t >= 1.0) return 0f;
            double u = 1.0 - t;
            return (float)System.Math.Abs(u * u * u * d.x + 3.0 * u * u * t * d.y + 3.0 * u * t * t * d.z + t * t * t * d.w);
        }

        sealed class GradeChoice
        {
            public Plan plan;
            public float metric, shift;
            public bool clear;
        }

        Plan PlanGradeCorridor(Finding row, out string reason)
        {
            reason = L("역 구내·건널목·중간 연결부가 있는 선로는 높이를 자동으로 바꿀 수 없습니다.", "Track with a station connection, crossing or intermediate connection cannot be adjusted automatically.");
            Entity a = OwnerOf(row.entity), b = OwnerOf(row.neighbor);
            Entity seedId = Live<Edge>(a) ? a : Live<Edge>(b) ? b : Entity.Null;
            Entity joint = Live<Node>(a) ? a : Live<Node>(b) ? b : Entity.Null;
            if (a != b && Live<Edge>(a) && Live<Edge>(b))
            {
                joint = CommonGradeNode(EntityManager.GetComponentData<Edge>(a), EntityManager.GetComponentData<Edge>(b), row.position);
                if (joint == Entity.Null) return null;
            }
            if (joint != Entity.Null)
            {
                reason = L("분기점·고정 노드나 중간 연결부에 걸친 경사입니다. 표시된 노드 주변의 높이를 직접 조정해 주세요.", "This grade crosses a branch, fixed node or intermediate connection. Adjust the elevations around the marked nodes manually.");
                if (!Movable(joint) || !EntityManager.HasBuffer<ConnectedEdge>(joint)) return null;
                var links = EntityManager.GetBuffer<ConnectedEdge>(joint, true);
                if (links.Length != 2) return null;
                if (seedId == Entity.Null) seedId = links[0].m_Edge;
                if (links[0].m_Edge != seedId && links[1].m_Edge != seedId) return null;
            }
            TrackTypes types = row.types != TrackTypes.None ? row.types :
                row.rail == "트램" ? TrackTypes.Tram : row.rail == "기차" ? TrackTypes.Train : TrackTypes.Train | TrackTypes.Tram;
            GradeEdge seed = ReadGradeEdge(seedId, types);
            if (seed == null) return null;

            bool steep = row.kind == "급경사";
            float threshold = steep ? seed.limit : BreakPercent;
            var edges = new List<GradeEdge> { seed };
            var nodes = new List<Entity> { seed.ends.m_Start, seed.ends.m_End };
            ExtendGradeRoute(edges, nodes, types, true);
            ExtendGradeRoute(edges, nodes, types, false);
            int focus = edges.IndexOf(seed), pivot = nodes.IndexOf(joint);
            float before = GradeMetric(steep, seed.profile);
            GradeProjection projection = null;
            if (joint != Entity.Null)
            {
                if (pivot <= 0 || pivot >= edges.Count) return null;
                GradeEdge left = edges[pivot - 1], right = edges[pivot];
                before = JointMetric(steep, left.Away(joint, left.profile), right.Away(joint, right.profile));
            }
            else if (row.neighbor == Entity.Null)
            {
                if (GradeLanes(seed).TryGetValue(row.entity, out projection))
                {
                    before = steep ? projection.before.x : projection.before.y;
                    threshold = steep ? projection.limit : BreakPercent;
                }
            }
            if (before < threshold || !math.isfinite(before))
            {
                reason = projection != null ? L("현재 주행선의 측정값이 이미 경사 기준 미만입니다.", "The current lane grade is already below the threshold.") :
                    L("선로 중심선에서 이 경사가 재현되지 않습니다. 표시된 주행선의 연결 모양을 확인해 주세요.", "The track centerline does not show this grade. Inspect the geometry of the marked lane connection.");
                return null;
            }
            int first = pivot < 0 ? focus : pivot - 1, last = pivot < 0 ? focus : pivot;
            var profiles = new Dictionary<Entity, Profile>();
            foreach (GradeEdge edge in edges) profiles.Add(edge.id, edge.profile);
            GradeChoice best = null;
            float minimumMean = float.PositiveInfinity;
            for (int count = last - first + 1; count <= math.min(edges.Count, MaxGradeEdges); count++)
            {
                for (int start = math.max(0, last - count + 1); start <= math.min(first, edges.Count - count); start++)
                {
                    var choice = FitGradeWindow(edges, nodes, start, count, focus, pivot, steep, before, threshold, projection, profiles, ref minimumMean);
                    if (choice == null) continue;
                    if (best == null || choice.clear && !best.clear ||
                        choice.clear == best.clear && (choice.metric < best.metric - 0.05f ||
                        math.abs(choice.metric - best.metric) <= 0.05f && choice.shift < best.shift))
                        best = choice;
                }
                if (best != null && best.clear) break;
            }
            if (best != null) return best.plan;
            reason = steep && minimumMean >= threshold && math.isfinite(minimumMean)
                ? string.Format(L("양 끝을 고정하면 검사한 구간의 최소 평균 경사는 {0:0.0}%입니다. {1:0.#}% 미만으로 낮추려면 선로를 늘리거나 끝 노드의 높이를 바꿔 주세요.", "With both ends fixed, the lowest average grade in the examined sections is {0:0.0}%. Extend the track or change an end node's elevation to reach a grade below {1:0.#}%."), minimumMean, threshold)
                : L("인접 선로에 새 급경사·경사 급변을 만들지 않고 개선할 수 있는 구간을 찾지 못했습니다. 표시된 노드 주변의 경사 길이나 높이를 조정해 주세요.", "No section can be improved without creating steep or abrupt grades on adjacent tracks. Adjust the length or elevation near the marked nodes.");
            return null;
        }

        GradeChoice FitGradeWindow(List<GradeEdge> edges, List<Entity> nodes, int start, int count, int focus, int pivot,
            bool steep, float before, float threshold, GradeProjection projection, Dictionary<Entity, Profile> profiles, ref float minimumMean)
        {
            int end = start + count;
            float startY = edges[start].Height(nodes[start]), endY = edges[end - 1].Height(nodes[end]);
            float run = 0f;
            for (int i = start; i < end; i++) run += edges[i].run;
            float mean = (endY - startY) / run;
            minimumMean = math.min(minimumMean, math.abs(100f * mean));

            var plan = new Plan();
            float distance = 0f, delta = 0f, maxShift = 0f, peak = 0f, metric = 0f;
            bool street = false, allBelowLimit = true;
            Profile previous = default(Profile);
            for (int i = start; i < end; i++)
            {
                GradeEdge edge = edges[i];
                Entity from = nodes[i], to = nodes[i + 1];
                float oldStart = edge.Height(from), oldEnd = edge.Height(to);
                distance += edge.run;
                // Move both curve ends at a joint by exactly the same delta as its node.
                // This preserves any existing small endpoint offsets.
                float nextDelta = i + 1 == end ? 0f : startY + distance * mean - oldEnd;
                bool forward = from == edge.ends.m_Start;
                float y1 = oldStart + delta, y2 = oldEnd + nextDelta;
                Curve next = Ramp(edge.original.m_Bezier, forward ? y1 : y2, forward ? y2 : y1);
                var oldShape = edge.original.m_Bezier;
                var shape = next.m_Bezier;
                float4 vertical = new float4(shape.a.y - oldShape.a.y, shape.b.y - oldShape.b.y,
                    shape.c.y - oldShape.c.y, shape.d.y - oldShape.d.y);
                float shift = PeakGradeShift(vertical);
                maxShift = math.max(maxShift, shift);
                if (!math.isfinite(shift) || maxShift > MaxGradeShift) return null;

                Profile profile = Geometry.Measure(shape, next.m_Length);
                float grade = profile.Grade.Value;
                if (!math.isfinite(grade) || (grade >= edge.limit &&
                    (edge.profile.Grade.Value < edge.limit || grade > edge.profile.Grade.Value + 0.02f)) ||
                    profile.GradeChange.Value >= BreakPercent) return null;
                if (i > start)
                {
                    float3 left = edges[i - 1].Away(from, previous), right = edge.Away(from, profile);
                    if (JointMetric(false, left, right) >= BreakPercent) return null;
                    if (i == pivot) metric = JointMetric(steep, left, right);
                }
                if (i == start && !GradeBoundaryFits(from, edge, profile, profiles)) return null;
                if (i + 1 == end && !GradeBoundaryFits(to, edge, profile, profiles)) return null;
                if (shift > 0.001f)
                    foreach (GradeProjection lane in GradeLanes(edge).Values)
                    {
                        if (lane == projection) continue;
                        float2 predicted = lane.Measure(vertical);
                        if (!math.all(math.isfinite(predicted)) ||
                            WorsensLaneGrade(lane.before.x, predicted.x, lane.limit) ||
                            WorsensLaneGrade(lane.before.y, predicted.y, BreakPercent)) return null;
                    }
                if (pivot < 0 && i == focus)
                {
                    if (projection == null) metric = GradeMetric(steep, profile);
                    else
                    {
                        float2 predicted = projection.Measure(vertical);
                        if (!math.all(math.isfinite(predicted)) ||
                            WorsensLaneGrade(projection.before.x, predicted.x, projection.limit) ||
                            WorsensLaneGrade(projection.before.y, predicted.y, BreakPercent)) return null;
                        metric = steep ? predicted.x : predicted.y;
                        allBelowLimit &= predicted.x < projection.limit;
                    }
                }
                allBelowLimit &= grade < edge.limit;
                peak = math.max(peak, grade);
                street |= edge.street;
                plan.edits.Add(new Edit { entity = edge.id, before = edge.original, after = next });
                if (i + 1 < end)
                {
                    float3 p = EntityManager.GetComponentData<Node>(to).m_Position;
                    p.y += nextDelta;
                    plan.nodes.Add(CaptureNode(to, edge.id, edges[i + 1].id, p));
                }
                previous = profile;
                delta = nextDelta;
            }
            if (before - metric < 0.05f || !math.isfinite(metric)) return null;
            bool clear = metric < threshold && allBelowLimit;
            string unit = steep ? "%" : "%p";
            string outcome = clear ? "" : L(" 수정 뒤에도 기준 이상의 경사가 남을 것으로 예상됩니다.", " Some grades are expected to remain above the threshold after repair.");
            string measure = projection == null ? L("진단 위치 경사", "Grade at the finding") : L("주행선 예상 최대 경사", "Estimated maximum lane grade");
            plan.label = string.Format(L("양 끝 높이를 고정하고 선로 {0}개를 평균 {1:0.0}% 경사로 맞춥니다. {2} {3:0.0}{4} → {5:0.0}{4}. 중심선 최대 경사 {6:0.0}%, 최대 높이 조정 {7:0.00} m.{8}{9}", "Set {0} track sections to an average grade of {1:0.0}% and keep both ends fixed. {2} {3:0.0}{4} → {5:0.0}{4}. Maximum centerline grade {6:0.0}%, maximum elevation change {7:0.00} m.{8}{9}"),
                count, math.abs(mean * 100f), steep ? measure : measure + L(" 차", " change"), before, unit, metric, peak,
                maxShift, outcome, street ? L(" 트램이 지나가는 도로의 높이도 함께 조정됩니다.", " This also adjusts the elevation of the road carrying the tram.") : "");
            return new GradeChoice { plan = plan, metric = metric, shift = maxShift, clear = clear };
        }

        static bool WorsensLaneGrade(float before, float after, float limit)
        {
            return after >= limit && (before < limit || after > before + 0.02f);
        }
    }
}
