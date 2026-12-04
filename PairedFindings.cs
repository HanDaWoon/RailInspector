using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Net;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        static (Entity, Entity, TrackTypes, string, bool) FindingKey(Entity lane, Entity neighbor, Finding row)
        {
            return neighbor != Entity.Null && neighbor.Index < lane.Index
                ? (neighbor, lane, row.types, row.kind, row.review)
                : (lane, neighbor, row.types, row.kind, row.review);
        }

        void PairTrackFindings()
        {
            // Keep every lane finding in results so repair and speed commands still
            // address real lanes, including the individual ends of a height step.
            var byLane = new Dictionary<(Entity, Entity, TrackTypes, string, bool), List<int>>();
            for (int index = 0; index < results.Count; index++)
            {
                var row = results[index];
                if (row.junction || IsScheduledStop(row)) continue;
                var key = FindingKey(row.entity, row.neighbor, row);
                if (!byLane.TryGetValue(key, out var indices)) byLane.Add(key, indices = new List<int>());
                indices.Add(index);
            }

            var peers = new Dictionary<(Entity, TrackTypes), Entity>();
            for (int index = 0; index < results.Count; index++)
            {
                var row = results[index];
                if (row.junction || row.pairPrimary.HasValue || IsScheduledStop(row)) continue;
                Entity lane = PairedTrackLane(row.entity, row.types, peers);
                if (lane == Entity.Null) continue;
                Entity neighbor = Entity.Null;
                if (row.neighbor != Entity.Null)
                {
                    neighbor = PairedTrackLane(row.neighbor, row.types, peers);
                    if (neighbor == Entity.Null) continue;
                }
                if (!byLane.TryGetValue(FindingKey(lane, neighbor, row), out var candidates)) continue;
                int match = -1;
                float nearest = float.PositiveInfinity;
                foreach (int i in candidates)
                {
                    var other = results[i];
                    if (i <= index || other.pairPrimary.HasValue || !SamePairedLocation(row, other)) continue;
                    float distance = math.distancesq(row.position, other.position);
                    if (distance >= nearest) continue;
                    nearest = distance;
                    match = i;
                }
                if (match < 0) continue;
                var peer = results[match];
                row.pairOther = match;
                peer.pairPrimary = index;
                row.pairPosition = peer.pairPosition = (row.position + peer.position) * 0.5f;
            }
        }

        bool SamePairedLocation(Finding row, Finding other)
        {
            if (!NearbyTrackPositions(row.position, other.position)) return false;
            if (row.neighbor != Entity.Null)
            {
                Entity[] nodes = MarkerNodes(row);
                Entity[] otherNodes = MarkerNodes(other);
                return nodes.Length == 1 && otherNodes.Length == 1 && nodes[0] == otherNodes[0];
            }
            Entity owner = OwnerOf(row.entity);
            var reference = EntityManager.GetComponentData<Curve>(Live<Curve>(owner) ? owner : row.entity).m_Bezier;
            return SameTrackChainage(reference, row.position, other.position);
        }

        static bool NearbyTrackPositions(float3 a, float3 b)
        {
            return math.distancesq(a.xz, b.xz) <= 15f * 15f && math.abs(a.y - b.y) <= 2.5f;
        }

        static bool SameTrackChainage(Bezier4x3 curve, float3 a, float3 b)
        {
            // Peaks are sampled every ~4 m per lane. Allow the two closest
            // samples of the same peak to land a little ahead or behind.
            curve.a.y = curve.b.y = curve.c.y = curve.d.y = a.y = b.y = 0f;
            MathUtils.Distance(curve, a, out float first);
            MathUtils.Distance(curve, b, out float second);
            if (!math.isfinite(first) || !math.isfinite(second)) return false;
            float distance = MathUtils.Length(MathUtils.Cut(curve, new float2(math.min(first, second), math.max(first, second))));
            return math.isfinite(distance) && distance <= 8f;
        }
    }
}
