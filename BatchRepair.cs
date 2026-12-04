using System;
using System.Collections.Generic;
using System.Diagnostics;
using Colossal.UI.Binding;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using SubLane = Game.Net.SubLane;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        sealed class LaneAddress
        {
            public Entity entity, owner, prefab;
            public Lane topology;
        }

        sealed class RepairTarget
        {
            public Finding finding;
            public LaneAddress lane, neighbor;
            public PathNode joint;
            public bool seam;
        }

        sealed class Batch
        {
            public readonly List<RepairTarget> sources = new List<RepairTarget>();
            public readonly List<RepairTarget> laneTargets = new List<RepairTarget>();
            public readonly HashSet<Entity> bends = new HashSet<Entity>();
            public readonly HashSet<Entity> rebuilding = new HashSet<Entity>();
            public readonly List<Plan> applied = new List<Plan>();
            public int sourceIndex, laneIndex;
            public int settleFrames;
            public bool replayAfterRebuild;
        }

        Batch batch;
        bool BatchRunning { get { return batch != null; } }
        ValueBinding<string> batchStatus;
        readonly List<Plan> lastBatch = new List<Plan>();
        // Populated and consumed in a single main-thread update. Never reuse an endpoint
        // index across frames, where the network tool can replace a lane or add a branch.
        Dictionary<PathNode, List<Entity>> seamIndex;

        void SetupBatch()
        {
            AddBinding(batchStatus = new ValueBinding<string>(Group, "batchStatus", ""));
            AddBinding(new TriggerBinding<int>(Group, "repairAll", StartBatch));
            AddBinding(new TriggerBinding<int>(Group, "repairGrades", version => StartBatch(version, true)));
            AddBinding(new TriggerBinding(Group, "stopBatch", () => { if (BatchRunning) EndBatch(true); }));
        }

        void ResetBatch()
        {
            batch = null;
            seamIndex = null;
            lastBatch.Clear();
            batchStatus.Update("");
        }

        LaneAddress Address(Entity entity, Dictionary<Entity, LaneAddress> cache)
        {
            if (entity == Entity.Null) return null;
            LaneAddress address;
            if (cache.TryGetValue(entity, out address)) return address;
            if (Live<Lane>(entity) && Live<PrefabRef>(entity))
                address = new LaneAddress {
                    entity = entity, owner = OwnerOf(entity),
                    prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab,
                    topology = EntityManager.GetComponentData<Lane>(entity)
                };
            cache.Add(entity, address);
            return address;
        }

        bool SameLane(Entity lane, LaneAddress address)
        {
            return Live<Curve>(lane) && Live<Game.Net.TrackLane>(lane) && Live<Lane>(lane) &&
                Live<PrefabRef>(lane) && OwnerOf(lane) == address.owner &&
                EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab == address.prefab &&
                EntityManager.GetComponentData<Lane>(lane).Equals(address.topology);
        }

        Entity ResolveLane(LaneAddress address)
        {
            if (SameLane(address.entity, address)) return address.entity;
            if (!IsCurrent(address.owner) || !EntityManager.HasBuffer<SubLane>(address.owner)) return Entity.Null;
            foreach (var sub in EntityManager.GetBuffer<SubLane>(address.owner, true))
            {
                if (SameLane(sub.m_SubLane, address))
                    return address.entity = sub.m_SubLane;
            }
            return Entity.Null;
        }

        bool OriginalJoint(RepairTarget target)
        {
            if (target.neighbor == null || !Live<Curve>(target.lane.entity) || !Live<Curve>(target.neighbor.entity)) return false;
            Lane a = target.lane.topology, b = target.neighbor.topology;
            var ca = EntityManager.GetComponentData<Curve>(target.lane.entity).m_Bezier;
            var cb = EntityManager.GetComponentData<Curve>(target.neighbor.entity).m_Bezier;
            float nearest = float.PositiveInfinity;
            for (int i = 0; i < 2; i++)
            {
                PathNode key = i == 0 ? a.m_StartNode : a.m_EndNode;
                for (int j = 0; j < 2; j++)
                {
                    if (!key.Equals(j == 0 ? b.m_StartNode : b.m_EndNode)) continue;
                    float3 p = i == 0 ? ca.a : ca.d, q = j == 0 ? cb.a : cb.d;
                    float d = math.distancesq(target.finding.position, (p + q) * 0.5f);
                    if (math.abs(p.y - q.y) >= StepMeters && d < nearest)
                    { nearest = d; target.joint = key; }
                }
            }
            return nearest <= 0.01f;
        }

        void StartBatch(int version)
        {
            StartBatch(version, false);
        }

        void StartBatch(int version, bool gradesOnly)
        {
            if (BatchRunning || requested || settleFrames > 0 || version != generation) return;
            ClearManualGradeResult();
            // A player may have corrected tracks since opening the report.
            ClearManualGrade();
            offered = null;
            results.Clear();
            generation++;
            preview.Update("{}");
            try { Scan(); }
            catch (Exception error)
            {
                UnityEngine.Debug.LogException(error);
                repairMessage = L("현재 선로를 검사하지 못해 일괄 수정을 시작할 수 없습니다.", "The scan failed. The batch repair did not start.");
                requested = true;
                return;
            }
            var work = new Batch();
            var addresses = new Dictionary<Entity, LaneAddress>();
            var sources = new HashSet<(Entity, Entity, string, TrackTypes, PathNode?, bool)>();
            var laneGrades = new List<RepairTarget>();
            foreach (Finding row in results)
            {
                if (!row.review || (gradesOnly && !IsGradeFinding(row.kind))) continue;
                var target = new RepairTarget { finding = row, lane = Address(row.entity, addresses),
                    neighbor = Address(row.neighbor, addresses), seam = row.kind == "높이 단차" };
                if (target.lane == null || (row.neighbor != Entity.Null && target.neighbor == null)) continue;
                if (target.seam)
                {
                    if (OriginalJoint(target)) work.laneTargets.Add(target);
                }
                else if (IsGradeFinding(row.kind))
                {
                    // Opposite directions on one edge can have different generated profiles.
                    work.sources.Add(target);
                    laneGrades.Add(target);
                }
                else
                {
                    // A bidirectional segment can report the same defect on multiple lanes.
                    // Only collapse inputs when the existing planner uses the same owners.
                    Entity other = target.neighbor == null ? Entity.Null : target.neighbor.owner;
                    if (sources.Add((target.lane.owner, other, row.kind, row.types, row.joint, row.junction)))
                        work.sources.Add(target);
                }
            }
            work.laneTargets.AddRange(laneGrades);
            batch = work;
            batchStatus.Update(gradesOnly ? L("도시 전체 선로의 경사를 확인하는 중…", "Checking track grades across the city…") : L("도시 전체 선로를 확인하는 중…", "Checking tracks across the city…"));
        }

        List<Entity> LanesAt(PathNode key)
        {
            List<Entity> cached;
            if (seamIndex != null && seamIndex.TryGetValue(key, out cached)) return cached;
            var neighbors = new Dictionary<PathNode, List<Entity>> { { key, new List<Entity>() } };
            IndexEndpoints(neighbors);
            return neighbors[key];
        }

        void IndexEndpoints(Dictionary<PathNode, List<Entity>> neighbors)
        {
            using (var entities = lanes.ToEntityArray(Allocator.Temp))
            {
                foreach (var e in entities)
                {
                    var lane = EntityManager.GetComponentData<Lane>(e);
                    List<Entity> list;
                    if (neighbors.TryGetValue(lane.m_StartNode, out list)) list.Add(e);
                    if (!lane.m_StartNode.Equals(lane.m_EndNode) && neighbors.TryGetValue(lane.m_EndNode, out list)) list.Add(e);
                }
            }
        }

        void ApplyTarget(RepairTarget target, GradeScope scope)
        {
            Entity lane = ResolveLane(target.lane);
            Entity neighbor = target.neighbor == null ? Entity.Null : ResolveLane(target.neighbor);
            if (lane == Entity.Null || (target.neighbor != null && neighbor == Entity.Null)) return;
            var row = target.finding;
            row.entity = lane;
            row.neighbor = neighbor;
            if (target.seam)
            {
                var ca = EntityManager.GetComponentData<Curve>(lane).m_Bezier;
                var cb = EntityManager.GetComponentData<Curve>(neighbor).m_Bezier;
                float3 p = target.lane.topology.m_StartNode.Equals(target.joint) ? ca.a : ca.d;
                float3 q = target.neighbor.topology.m_StartNode.Equals(target.joint) ? cb.a : cb.d;
                if (math.abs(p.y - q.y) < StepMeters) return;
                row.position = (p + q) * 0.5f;
            }
            string reason;
            Plan plan = PreparePlan(row, out reason, scope);
            if (plan == null || !Matches(plan, false)) return;
            if (!target.seam && !IsGradeFinding(row.kind))
            {
                Entity source = plan.nodes.Count > 0 ? plan.nodes[0].node : plan.edits[0].entity;
                if (!batch.bends.Add(source)) return;
            }
            // A second grade finding can share only part of this corridor. Its planner
            // remeasures the source curves after this edit before offering another repair.
            if (!Apply(plan, true)) throw new InvalidOperationException("RailInspector batch apply failed");
            batch.applied.Add(plan);
            foreach (Edit edit in plan.edits)
            {
                if (edit.IsLane) savedLanes.Add(edit);
                else
                {
                    TrackRebuild(batch.rebuilding, edit);
                    batch.replayAfterRebuild = true;
                }
            }
        }

        void TickBatch()
        {
            try
            {
                batch.rebuilding.RemoveWhere(e => !Live<Updated>(e));
                if (batch.rebuilding.Count > 0)
                {
                    if (batch.settleFrames < 180) batch.settleFrames++;
                    batchStatus.Update(batch.settleFrames >= 180
                        ? L("선로 재생성을 기다리는 중입니다. 일시 정지 중이면 게임을 재생하면 남은 수정을 계속합니다.", "Waiting for the game to rebuild the tracks. Resume the simulation to continue the batch.")
                        : L("게임에서 수정한 선로를 다시 생성하는 중…", "The game is rebuilding the edited tracks…"));
                    return;
                }
                if (batch.replayAfterRebuild)
                {
                    ReplaySavedLanes();
                    batch.replayAfterRebuild = false;
                    batch.settleFrames = 0;
                }
                var timer = Stopwatch.StartNew();
                while (batch.sourceIndex < batch.sources.Count)
                {
                    ApplyTarget(batch.sources[batch.sourceIndex++], GradeScope.Network);
                    // Subsequent grade estimates depend on the newly generated running lanes.
                    if (batch.rebuilding.Count > 0 || timer.ElapsedMilliseconds >= 6) break;
                }
                if (batch.rebuilding.Count > 0 || batch.sourceIndex < batch.sources.Count)
                {
                    batchStatus.Update(string.Format(L("선로 형상 확인 중 {0}/{1}", "Checking track geometry {0}/{1}"), batch.sourceIndex, batch.sources.Count));
                    return;
                }
                if (batch.laneIndex < batch.laneTargets.Count)
                {
                    int end = Math.Min(batch.laneIndex + 128, batch.laneTargets.Count);
                    seamIndex = new Dictionary<PathNode, List<Entity>>();
                    for (int i = batch.laneIndex; i < end; i++)
                    {
                        RepairTarget target = batch.laneTargets[i];
                        if (target.seam) IndexKey(target.joint);
                        else
                        {
                            IndexKey(target.lane.topology.m_StartNode);
                            IndexKey(target.lane.topology.m_EndNode);
                            if (target.neighbor != null)
                            {
                                IndexKey(target.neighbor.topology.m_StartNode);
                                IndexKey(target.neighbor.topology.m_EndNode);
                            }
                        }
                    }
                    IndexEndpoints(seamIndex);
                    do
                    {
                        ApplyTarget(batch.laneTargets[batch.laneIndex++], GradeScope.Lane);
                    } while (batch.laneIndex < end && timer.ElapsedMilliseconds < 6);
                    if (batch.laneIndex < batch.laneTargets.Count)
                    {
                        batchStatus.Update(string.Format(L("주행선 높이 확인 중 {0}/{1}", "Checking lane elevations {0}/{1}"), batch.laneIndex, batch.laneTargets.Count));
                        return;
                    }
                }
                EndBatch(false);
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogException(ex);
                EndBatch(true);
            }
            finally { seamIndex = null; }
        }

        void IndexKey(PathNode key)
        {
            if (!seamIndex.ContainsKey(key)) seamIndex.Add(key, new List<Entity>());
        }

        void EndBatch(bool interrupted)
        {
            if (batch.applied.Count > 0)
            {
                last = null;
                lastBatch.Clear();
                lastBatch.AddRange(batch.applied);
                undoAvailable.Update(true);
            }
            repairMessage = interrupted ? string.Format(L("일괄 수정 중단 · 적용 {0}건.", "Batch stopped. Applied {0} repairs."), batch.applied.Count) :
                batch.rebuilding.Count > 0 ? string.Format(L("일괄 수정 {0}건 적용. 재생성 중인 구간은 게임 재생 후 다시 검사하세요.", "Applied {0} batch repairs. Resume the game and rescan the sections being rebuilt."), batch.applied.Count) :
                batch.applied.Count == 0 ? L("자동으로 수정할 수 있는 구간이 없습니다.", "No sections can be repaired automatically.") :
                string.Format(L("일괄 수정 {0}건 적용. 목록에 남은 진단을 표시합니다.", "Applied {0} batch repairs. The list shows the remaining findings."), batch.applied.Count);
            if (batch.rebuilding.Count > 0)
            {
                settling.UnionWith(batch.rebuilding);
                settleFrames = 1;
            }
            batch = null;
            nextCheck = 0;
            requested = true;
            batchStatus.Update("");
        }

        void UndoBatch()
        {
            // Validate the entire chain before changing the city. For overlapping
            // segments, the following edit's before-shape is the earlier after-shape.
            var curves = new Dictionary<Entity, Edit>();
            var nodes = new Dictionary<Entity, NodeEdit>();
            for (int i = lastBatch.Count - 1; i >= 0; i--)
            {
                Plan plan = lastBatch[i];
                if (!ResolveUndoLanes(plan, curves) || !Matches(plan, true, curves, nodes))
                {
                    repairMessage = L("선로가 다시 편집되어 일괄 수정을 되돌릴 수 없습니다.", "The tracks have been edited again, so this batch cannot be undone.");
                    requested = true;
                    return;
                }
                foreach (Edit edit in plan.edits) curves[edit.entity] = edit;
                foreach (NodeEdit node in plan.nodes) nodes[node.node] = node;
            }
            int firstUndone = lastBatch.Count;
            for (int i = lastBatch.Count - 1; i >= 0; i--)
            {
                Plan plan = lastBatch[i];
                if (!Apply(plan, false)) break;
                firstUndone = i;
            }
            if (firstUndone > 0)
            {
                for (int i = firstUndone; i < lastBatch.Count; i++)
                {
                    if (!Apply(lastBatch[i], true))
                    {
                        // The suffix is already undone. Keep only edits still applied
                        // in persistence and history if the engine rejects the replay.
                        foreach (Plan undone in lastBatch.GetRange(i, lastBatch.Count - i))
                            foreach (Edit edit in undone.edits) savedLanes.Remove(edit);
                        lastBatch.RemoveRange(i, lastBatch.Count - i);
                        repairMessage = L("일부 구간만 되돌렸습니다. 남은 수정은 다시 되돌릴 수 있습니다.", "Some sections were reverted. Use Undo again for the remaining repairs.");
                        undoAvailable.Update(lastBatch.Count > 0);
                        requested = true;
                        return;
                    }
                }
                repairMessage = L("되돌리기 중 오류가 발생하여 일괄 수정 상태로 복구했습니다.", "Undo failed. The batch edits were restored.");
                requested = true;
                return;
            }
            var removed = new HashSet<Edit>();
            foreach (Plan plan in lastBatch)
                foreach (Edit edit in plan.edits)
                {
                    if (edit.IsLane) removed.Add(edit);
                    else TrackRebuild(settling, edit);
                }
            savedLanes.RemoveAll(removed.Contains);
            repairMessage = string.Format(L("일괄 수정 {0}건을 되돌렸습니다.", "Undid {0} batch repairs."), lastBatch.Count);
            lastBatch.Clear();
            offered = null;
            undoAvailable.Update(false);
            preview.Update("{}");
            if (settling.Count == 0) requested = true;
            else settleFrames = 1;
        }

        bool ResolveUndoLanes(Plan plan, Dictionary<Entity, Edit> curves)
        {
            foreach (Edit edit in plan.edits)
            {
                if (!edit.IsLane || IsLaneOf(edit, edit.entity)) continue;
                if (!IsCurrent(edit.owner) || !EntityManager.HasBuffer<SubLane>(edit.owner)) return false;
                Entity found = Entity.Null;
                foreach (var sub in EntityManager.GetBuffer<SubLane>(edit.owner, true))
                {
                    Entity lane = sub.m_SubLane;
                    if (!IsLaneOf(edit, lane)) continue;
                    Edit prior;
                    Curve shape = curves != null && curves.TryGetValue(lane, out prior) ? prior.before : EntityManager.GetComponentData<Curve>(lane);
                    if (!Same(shape.m_Bezier, edit.after.m_Bezier)) continue;
                    if (found != Entity.Null) return false;
                    found = lane;
                }
                if (found == Entity.Null) return false;
                edit.entity = found;
            }
            return true;
        }
    }
}
