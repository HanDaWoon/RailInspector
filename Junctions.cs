using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Net;
using Game.Pathfind;
using Unity.Entities;
using Unity.Mathematics;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        void ClassifyJunctions(Dictionary<PathNode, List<End>> ends)
        {
            // Only public rail lanes made it into this index. A branch is a choice
            // of paths on the same kind of rail at one exact game path node.
            var branches = new Dictionary<PathNode, TrackTypes>();
            foreach (var entry in ends)
            {
                if (entry.Value.Count < 3) continue;
                TrackTypes types = TrackTypes.None;
                if (HasThreeArms(entry.Key, entry.Value, TrackTypes.Train)) types |= TrackTypes.Train;
                if (HasThreeArms(entry.Key, entry.Value, TrackTypes.Tram)) types |= TrackTypes.Tram;
                if (types != TrackTypes.None) branches.Add(entry.Key, types);
            }

            foreach (var row in results)
            {
                if (row.joint.HasValue)
                {
                    row.junction = BranchAt(branches, row.joint.Value, row.types) ||
                        SwitchOverlapAt(row.entity, row) || SwitchOverlapAt(row.neighbor, row);
                    continue;
                }

                // A node lane is the turn itself. A long mainline edge may have a
                // turnout at one end and an unrelated problem far along the edge.
                var lane = EntityManager.GetComponentData<Lane>(row.entity);
                row.junction = (EntityManager.HasComponent<NodeLane>(row.entity) &&
                    (BranchAt(branches, lane.m_StartNode, row.types) || BranchAt(branches, lane.m_EndNode, row.types))) ||
                    SwitchOverlapAt(row.entity, row);
            }
        }

        bool HasThreeArms(PathNode joint, List<End> ends, TrackTypes type)
        {
            PathNode first = default(PathNode), second = default(PathNode);
            int count = 0;
            foreach (var end in ends)
            {
                if ((end.types & type) == 0) continue;
                var lane = EntityManager.GetComponentData<Lane>(end.entity);
                var arm = lane.m_StartNode.Equals(joint) ? lane.m_EndNode : lane.m_StartNode;
                if (arm.Equals(joint) || (count >= 1 && arm.Equals(first)) || (count >= 2 && arm.Equals(second))) continue;
                if (count == 2) return true;
                if (count == 0) first = arm;
                else second = arm;
                count++;
            }
            return false;
        }

        static bool BranchAt(Dictionary<PathNode, TrackTypes> branches, PathNode joint, TrackTypes type)
        {
            TrackTypes shared;
            return branches.TryGetValue(joint, out shared) && (shared & type) != 0;
        }

        bool SwitchOverlapAt(Entity entity, Finding row)
        {
            if (entity == Entity.Null) return false;
            var flags = EntityManager.GetComponentData<TrackLane>(entity).m_Flags;
            if ((flags & (TrackLaneFlags.Switch | TrackLaneFlags.DoubleSwitch)) == 0) return false;
            // A node lane is one generated movement through the switch. Its tightest
            // bend can be between the two merge ranges, especially on a crossover.
            bool connector = !row.joint.HasValue && EntityManager.HasComponent<NodeLane>(entity);
            if (!EntityManager.HasBuffer<LaneOverlap>(entity))
                return connector;

            int sample = 0;
            if (row.joint.HasValue)
            {
                var lane = EntityManager.GetComponentData<Lane>(entity);
                bool start = lane.m_StartNode.Equals(row.joint.Value), end = lane.m_EndNode.Equals(row.joint.Value);
                sample = start != end ? (start ? 0 : 255) : OverlapPosition(entity, row.position);
            }
            else if (!connector)
            {
                sample = OverlapPosition(entity, row.position);
            }
            foreach (var overlap in EntityManager.GetBuffer<LaneOverlap>(entity, true))
            {
                // Rail-to-road merges and rail diamonds also have overlaps but do
                // not connect two rail routes. The game uses these two merge bits
                // with Track to set its Switch and DoubleSwitch lane flags.
                if ((overlap.m_Flags & OverlapFlags.Track) == 0 ||
                    (overlap.m_Flags & (OverlapFlags.MergeStart | OverlapFlags.MergeEnd)) == 0) continue;
                if (!connector && (sample < math.min((int)overlap.m_ThisStart, overlap.m_ThisEnd) ||
                    sample > math.max((int)overlap.m_ThisStart, overlap.m_ThisEnd))) continue;
                var other = overlap.m_Other;
                if (!Live<TrackLane>(other) || !Live<Game.Prefabs.PrefabRef>(other) || IsBuildingTrack(other)) continue;
                var prefab = EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(other).m_Prefab;
                if (Live<Game.Prefabs.TrackLaneData>(prefab) &&
                    (EntityManager.GetComponentData<Game.Prefabs.TrackLaneData>(prefab).m_TrackTypes & row.types) != 0) return true;
            }
            return false;
        }

        int OverlapPosition(Entity entity, float3 point)
        {
            var curve = EntityManager.GetComponentData<Curve>(entity);
            MathUtils.Distance(curve.m_Bezier, point, out float t);
            return (int)math.round(math.saturate(t) * 255f);
        }
    }
}
