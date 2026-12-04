using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Net;
using PathNode = Game.Pathfind.PathNode;
using Unity.Entities;
using Unity.Mathematics;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        bool IsPairableTrack(Entity lane, Entity owner, TrackTypes types)
        {
            return OwnerOf(lane) == owner && (ReadPublicRailTypes(lane) & (TrackTypes.Train | TrackTypes.Tram)) == types;
        }

        Entity PairedTrackLane(Entity lane, TrackTypes types, Dictionary<(Entity, TrackTypes), Entity> cached)
        {
            if (types == TrackTypes.None || lane == Entity.Null) return Entity.Null;
            var key = (lane, types);
            if (cached.TryGetValue(key, out var paired)) return paired;
            var owner = OwnerOf(lane);
            if (owner == Entity.Null || !IsPairableTrack(lane, owner, types) || !EntityManager.HasBuffer<SubLane>(owner))
                return cached[key] = Entity.Null;

            if (Live<Edge>(owner) && Live<EdgeLane>(lane))
                paired = PairedEdgeTrack(lane, owner, types);
            else if (Live<Node>(owner) && Live<NodeLane>(lane))
                paired = PairedNodeTrack(lane, owner, types, cached);
            cached[key] = paired;
            if (paired != Entity.Null) cached[(paired, types)] = lane;
            return paired;
        }

        Entity PairedEdgeTrack(Entity lane, Entity owner, TrackTypes types)
        {
            Entity paired = Entity.Null;
            bool containsLane = false;
            foreach (var sub in EntityManager.GetBuffer<SubLane>(owner, true))
            {
                var candidate = sub.m_SubLane;
                if (candidate == lane) { containsLane = true; continue; }
                if (candidate == paired || !Live<EdgeLane>(candidate) || !IsPairableTrack(candidate, owner, types))
                    continue;
                if (paired != Entity.Null) return Entity.Null;
                paired = candidate;
            }
            return containsLane && AreParallelTrackLanes(lane, paired) ? paired : Entity.Null;
        }

        static bool ConnectsTrackPorts(Lane path, PathNode start, PathNode end)
        {
            return path.m_StartNode.Equals(start) && path.m_EndNode.Equals(end) ||
                path.m_StartNode.Equals(end) && path.m_EndNode.Equals(start);
        }

        Entity PairedNodeTrack(Entity lane, Entity node, TrackTypes types, Dictionary<(Entity, TrackTypes), Entity> cached)
        {
            if (!EntityManager.HasBuffer<ConnectedEdge>(node)) return Entity.Null;
            var connections = EntityManager.GetBuffer<ConnectedEdge>(node, true);
            if (connections.Length != 2) return Entity.Null;
            var first = connections[0].m_Edge;
            var second = connections[1].m_Edge;
            if (first == second || !Live<Edge>(first) || !Live<Edge>(second)) return Entity.Null;
            var a = EntityManager.GetComponentData<Edge>(first);
            var b = EntityManager.GetComponentData<Edge>(second);
            if (a.m_Start != node && a.m_End != node || b.m_Start != node && b.m_End != node) return Entity.Null;

            var path = EntityManager.GetComponentData<Lane>(lane);
            int start = path.m_StartNode.GetOwnerIndex(), end = path.m_EndNode.GetOwnerIndex();
            if (!(start == first.Index && end == second.Index || start == second.Index && end == first.Index))
                return Entity.Null;
            if (!PairedTrackEndpoint(node, path.m_StartNode, types, cached, out var startPeer) ||
                !PairedTrackEndpoint(node, path.m_EndNode, types, cached, out var endPeer))
                return Entity.Null;

            Entity paired = Entity.Null;
            bool containsLane = false;
            foreach (var sub in EntityManager.GetBuffer<SubLane>(node, true))
            {
                var candidate = sub.m_SubLane;
                if (candidate == lane) { containsLane = true; continue; }
                if (candidate == paired || !Live<NodeLane>(candidate) || !IsPairableTrack(candidate, node, types))
                    continue;
                var turn = EntityManager.GetComponentData<Lane>(candidate);
                if (ConnectsTrackPorts(turn, path.m_StartNode, path.m_EndNode)) return Entity.Null;
                if (!ConnectsTrackPorts(turn, startPeer, endPeer)) continue;
                if (paired != Entity.Null) return Entity.Null;
                paired = candidate;
            }
            return containsLane && AreParallelTrackLanes(lane, paired) ? paired : Entity.Null;
        }

        bool PairedTrackEndpoint(Entity node, PathNode port, TrackTypes types, Dictionary<(Entity, TrackTypes), Entity> cached, out PathNode peerPort)
        {
            peerPort = default;
            var lane = EdgeLaneAt(node, port, types);
            var paired = PairedTrackLane(lane, types, cached);
            if (paired == Entity.Null) return false;
            var path = EntityManager.GetComponentData<Lane>(lane);
            bool start = path.m_StartNode.Equals(port), end = path.m_EndNode.Equals(port);
            if (start == end) return false;
            var a = EntityManager.GetComponentData<Curve>(lane).m_Bezier;
            var b = EntityManager.GetComponentData<Curve>(paired).m_Bezier;
            var otherPath = EntityManager.GetComponentData<Lane>(paired);
            peerPort = start != OppositeCurveDirection(a, b) ? otherPath.m_StartNode : otherPath.m_EndNode;
            return true;
        }

        bool AreParallelTrackLanes(Entity first, Entity second)
        {
            return second != Entity.Null && ParallelTrackCurves(EntityManager.GetComponentData<Curve>(first).m_Bezier,
                EntityManager.GetComponentData<Curve>(second).m_Bezier);
        }

        static bool OppositeCurveDirection(Bezier4x3 first, Bezier4x3 second)
        {
            float forward = math.distancesq(first.a, second.a) + math.distancesq(first.d, second.d);
            float reverse = math.distancesq(first.a, second.d) + math.distancesq(first.d, second.a);
            return reverse < forward;
        }

        static float2 AlongTrack(Bezier4x3 curve, int sample, int sections, float t)
        {
            if (sample == 0) return Geometry.EndpointDirection(curve.a, curve.b, curve.c, curve.d).xz;
            if (sample == sections) return -Geometry.EndpointDirection(curve.d, curve.c, curve.b, curve.a).xz;
            return MathUtils.Tangent(curve, t).xz;
        }

        internal static bool ParallelTrackCurves(Bezier4x3 first, Bezier4x3 second)
        {
            if (OppositeCurveDirection(first, second))
                second = new Bezier4x3(second.d, second.c, second.b, second.a);

            // Check the middle as well as the ends. Crossover tracks can have parallel
            // approaches, yet pass to opposite sides or cross the other rail in between.
            const int sections = 8;
            float side = 0f, minSpacing = float.PositiveInfinity, maxSpacing = 0f;
            for (int i = 0; i <= sections; i++)
            {
                float t = (float)i / sections;
                var a = math.normalizesafe(AlongTrack(first, i, sections, t));
                var b = math.normalizesafe(AlongTrack(second, i, sections, t));
                if (math.dot(a, b) < 0.94f) return false;
                var tangent = math.normalizesafe(a + b);
                var displacement = MathUtils.Position(second, t) - MathUtils.Position(first, t);
                float lateral = math.dot(displacement.xz, new float2(-tangent.y, tangent.x));
                float spacing = math.abs(lateral);
                if (!math.all(math.isfinite(displacement)) || math.abs(displacement.y) > 1f ||
                    math.abs(math.dot(displacement.xz, tangent)) > 4f ||
                    spacing < 0.8f || spacing > 20f || side * lateral < 0f)
                    return false;
                side = lateral;
                minSpacing = math.min(minSpacing, spacing);
                maxSpacing = math.max(maxSpacing, spacing);
            }
            return minSpacing >= 0.5f * maxSpacing;
        }
    }
}
