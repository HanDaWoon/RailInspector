using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game.Common;
using Game.Net;
using PathNode = Game.Pathfind.PathNode;
using SubLane = Game.Net.SubLane;
using CarLane = Game.Net.CarLane;
using Game.Prefabs;
using Game.Tools;
using Newtonsoft.Json;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using TrackLane = Game.Net.TrackLane;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        // Source curves are saved by the game. A generated travel lane can be replaced
        // during a network rebuild, so retain its exact original and corrected shape.
        sealed class Edit
        {
            public Entity entity, owner, prefab, start, end;
            public Lane topology;
            public Curve before, after;
            public float oldRailBend, newRailBend, oldRoadBend, newRoadBend;
            public bool elevated;
            public float2 elevationBefore, elevationAfter;
            public bool IsLane
            {
                get
                {
                    return owner != Entity.Null;
                }
            }
        }

        sealed class NodeEdit
        {
            public Entity node, left, right;
            public float3 before, after;
            public bool elevated;
            public float2 elevation;
        }

        sealed class Plan
        {
            public string label;
            public readonly List<Edit> edits = new List<Edit>();
            public readonly List<NodeEdit> nodes = new List<NodeEdit>();
            public readonly Dictionary<Entity, float3> anchors = new Dictionary<Entity, float3>();
        }

        NodeEdit CaptureNode(Entity node, Entity left, Entity right, float3 after)
        {
            var edit = new NodeEdit {
                node = node, left = left, right = right, after = after,
                before = EntityManager.GetComponentData<Node>(node).m_Position,
                elevated = EntityManager.HasComponent<Elevation>(node)
            };
            if (edit.elevated) edit.elevation = EntityManager.GetComponentData<Elevation>(node).m_Elevation;
            return edit;
        }

        ValueBinding<string> preview;
        ValueBinding<bool> undoAvailable;
        readonly List<Edit> savedLanes = new List<Edit>();
        Plan offered, last;
        int offeredIndex = -1, offeredVersion, settleFrames;
        readonly HashSet<Entity> settling = new HashSet<Entity>();
        float nextCheck;
        ValueBinding<string> repairStatus;
        string repairText;
        string repairMessage
        {
            get { return repairText; }
            set
            {
                repairText = value;
                repairStatus.Update(value ?? "");
            }
        }
        void SetupRepair()
        {
            AddBinding(repairStatus = new ValueBinding<string>(Group, "repairStatus", ""));
            SetupBatch();
            SetupManualGrade();
            SetupSpeedControl();
            AddBinding(preview = new ValueBinding<string>(Group, "preview", "{}"));
            AddBinding(undoAvailable = new ValueBinding<bool>(Group, "canUndo", false));
            AddBinding(new TriggerBinding<int, int>(Group, "repair", Repair));
            AddBinding(new TriggerBinding(Group, "undo", Undo));
        }

        void ClearRepairSession()
        {
            ClearManualGradeResult();
            ResetBatch();
            last = offered = null;
            repairMessage = null;
            settleFrames = 0;
            settling.Clear();
            nextCheck = 0;
            savedLanes.Clear();
            ClearSpeedControlSession();
            preview.Update("{}");
            undoAvailable.Update(false);
        }

        bool Live<T>(Entity e)
            where T : unmanaged, IComponentData
        {
            return e != Entity.Null && IsCurrent(e) && !EntityManager.HasComponent<Temp>(e) && EntityManager.HasComponent<T>(e);
        }

        Entity OwnerOf(Entity lane)
        {
            return Live<Owner>(lane) ? EntityManager.GetComponentData<Owner>(lane).m_Owner : Entity.Null;
        }

        static bool Near(float3 a, float3 b)
        {
            return math.distancesq(a, b) < 0.000001f;
        }

        static bool Same(Bezier4x3 a, Bezier4x3 b)
        {
            return Near(a.a, b.a) && Near(a.b, b.b) && Near(a.c, b.c) && Near(a.d, b.d);
        }

        static Curve WithShape(Bezier4x3 shape)
        {
            return new Curve
            {
                m_Bezier = shape,
                m_Length = MathUtils.Length(shape)
            };
        }

        void Preview(int version, int index, Finding row)
        {
            offered = null;
            offeredVersion = version;
            offeredIndex = index;
            PreviewSpeedControl(version, index, row);
            string reason = "";
            offered = PreparePlan(row, out reason);
            preview.Update(JsonConvert.SerializeObject(new { version, index, nodes = MarkerNodeIds(row), enabled = offered != null, text = offered == null ? reason : offered.label }));
        }

        enum GradeScope { Any, Network, Lane }

        Plan PreparePlan(Finding row, out string reason, GradeScope scope = GradeScope.Any)
        {
            var plan = BuildPlan(row, out reason, scope);
            if (plan == null) return null;
            return PrepareSourceEdits(plan, IsGradeFinding(row.kind), out reason);
        }

        Plan PrepareSourceEdits(Plan plan, bool grade, out string reason)
        {
            reason = null;
            foreach (Edit edit in plan.edits)
            {
                if (edit.IsLane) continue;
                var edge = EntityManager.GetComponentData<Edge>(edit.entity);
                edit.start = edge.m_Start;
                edit.end = edge.m_End;
                if (!Live<Node>(edit.start) || !Live<Node>(edit.end))
                {
                    reason = L("선로의 끝 노드를 확인할 수 없습니다. 다시 검사해 주세요.", "The track endpoints could not be confirmed. Rescan the track.");
                    return null;
                }
                plan.anchors[edit.start] = EntityManager.GetComponentData<Node>(edit.start).m_Position;
                plan.anchors[edit.end] = EntityManager.GetComponentData<Node>(edit.end).m_Position;
                edit.elevated = EntityManager.HasComponent<Elevation>(edit.entity);
                if (edit.elevated)
                {
                    edit.elevationBefore = edit.elevationAfter = EntityManager.GetComponentData<Elevation>(edit.entity).m_Elevation;
                    // The game samples elevation at both nodes and the midpoint of the edge.
                    if (grade)
                        edit.elevationAfter += MathUtils.Position(edit.after.m_Bezier, 0.5f).y - MathUtils.Position(edit.before.m_Bezier, 0.5f).y;
                }
            }
            foreach (NodeEdit node in plan.nodes) plan.anchors.Remove(node.node);
            return plan;
        }

        static bool IsGradeFinding(string kind)
        {
            return kind == "급경사" || kind == "경사 급변" || kind == "수직 굴곡 감속";
        }

        Plan BuildPlan(Finding row, out string reason, GradeScope scope)
        {
            if (!row.review)
            {
                reason = null;
                return null;
            }
            if (IsBuildingTrack(row.entity) || IsBuildingTrack(row.neighbor))
            {
                reason = L("건물 내부 선로는 검사 및 수정 대상에서 제외됩니다.", "Track inside buildings is excluded from inspection and repair.");
                return null;
            }
            if (row.kind == "높이 단차")
                return PlanSeam(row, out reason);
            if (IsGradeFinding(row.kind))
            {
                if (scope == GradeScope.Lane) return PlanLaneGrade(row, out reason);
                var corridor = PlanGradeCorridor(row, out reason);
                if (corridor != null || scope == GradeScope.Network) return corridor;
                var lane = PlanLaneGrade(row, out string laneReason);
                if (lane == null && !string.IsNullOrEmpty(laneReason)) reason += " " + laneReason;
                return lane;
            }
            return PlanBend(row, out reason);
        }

        Plan PlanSeam(Finding row, out string reason)
        {
            reason = L("연결 상태가 달라졌습니다. 다시 검사해 주세요.", "The connection changed. Rescan the track.");
            if (!Live<Lane>(row.entity) || !Live<Lane>(row.neighbor) || !Live<Curve>(row.entity) || !Live<Curve>(row.neighbor))
                return null;
            var a = EntityManager.GetComponentData<Lane>(row.entity);
            var b = EntityManager.GetComponentData<Lane>(row.neighbor);
            var ca = EntityManager.GetComponentData<Curve>(row.entity).m_Bezier;
            var cb = EntityManager.GetComponentData<Curve>(row.neighbor).m_Bezier;
            PathNode key = default(PathNode);
            float best = float.PositiveInfinity;
            for (int i = 0; i < 2; i++)
                for (int j = 0; j < 2; j++)
                {
                    var k = i == 0 ? a.m_StartNode : a.m_EndNode;
                    if (!k.Equals(j == 0 ? b.m_StartNode : b.m_EndNode))
                        continue;
                    float3 p = i == 0 ? ca.a : ca.d, q = j == 0 ? cb.a : cb.d;
                    float distance = math.distancesq((p + q) * 0.5f, row.position);
                    if (distance < best && math.abs(p.y - q.y) >= StepMeters)
                    {
                        key = k;
                        best = distance;
                    }
                }

            if (best > 0.01f)
                return null;
            var connected = new List<Edit>();
            var starts = new List<bool>();
            float sum = 0, edgeSum = 0;
            int edgeCount = 0;
            float? buildingHeight = null;
            foreach (Entity e in LanesAt(key))
            {
                var lane = EntityManager.GetComponentData<Lane>(e);
                bool start = lane.m_StartNode.Equals(key), end = lane.m_EndNode.Equals(key);
                if (!start && !end)
                    continue;
                var curve = EntityManager.GetComponentData<Curve>(e);
                if (IsBuildingTrack(e))
                {
                    // Keep every facility endpoint fixed, including both ends of a loop.
                    if ((start && !AnchorHeight(ref buildingHeight, curve.m_Bezier.a.y)) ||
                        (end && !AnchorHeight(ref buildingHeight, curve.m_Bezier.d.y)))
                    {
                        reason = L("건물 쪽 선로 끝 높이가 서로 달라 이 연결부를 자동으로 맞출 수 없습니다.", "The track ends inside the building are at different elevations. This connection cannot be aligned automatically.");
                        return null;
                    }
                    continue;
                }
                var owner = OwnerOf(e);
                if (start && end || !IsCurrent(owner) || !EntityManager.HasBuffer<SubLane>(owner))
                {
                    reason = L("이 연결부의 주행선을 개별적으로 복원할 수 없습니다.", "The lanes in this connection cannot be restored individually.");
                    return null;
                }

                var prefab = EntityManager.GetComponentData<PrefabRef>(e).m_Prefab;
                if (!Live<NetLaneData>(prefab) || !Live<TrackLaneData>(prefab))
                    return null;
                float y = start ? curve.m_Bezier.a.y : curve.m_Bezier.d.y;
                sum += y;
                if (EntityManager.HasComponent<EdgeLane>(e))
                {
                    edgeSum += y;
                    edgeCount++;
                }

                connected.Add(new Edit { entity = e, owner = owner, prefab = prefab, before = curve, topology = lane });
                starts.Add(start);
            }

            if (connected.Count < 2)
                return null;
            float height = buildingHeight ?? (edgeCount > 0 ? edgeSum / edgeCount : sum / connected.Count);
            var plan = new Plan();
            float maxChange = 0;
            for (int i = 0; i < connected.Count; i++)
            {
                var edit = connected[i];
                var shape = edit.before.m_Bezier;
                float delta = height - (starts[i] ? shape.a.y : shape.d.y);
                if (math.abs(delta) < 0.001f)
                    continue;
                maxChange = math.max(maxChange, math.abs(delta));
                if (starts[i])
                {
                    shape.a.y = height;
                    shape.b.y += delta;
                }
                else
                {
                    shape.d.y = height;
                    shape.c.y += delta;
                }

                edit.after = WithShape(shape);
                plan.edits.Add(edit);
            }

            plan.label = string.Format(L("주행선 {0}개의 끝 높이를 맞춥니다. 최대 높이 조정 {1:0.00} m. 노반 외형은 별개입니다.", "Align the endpoints of {0} lanes. Maximum elevation change {1:0.00} m. The visible trackbed may still have a step."), plan.edits.Count, maxChange);
            return plan.edits.Count > 0 ? plan : null;
        }

        static bool AnchorHeight(ref float? fixedHeight, float height)
        {
            if (!fixedHeight.HasValue) fixedHeight = height;
            return math.abs(fixedHeight.Value - height) < 0.001f;
        }

        bool Movable(Entity e)
        {
            return IsCurrent(e) && !EntityManager.HasComponent<Temp>(e) && !EntityManager.HasComponent<Fixed>(e) && !EntityManager.HasComponent<Owner>(e) && !EntityManager.HasComponent<Game.Net.OutsideConnection>(e);
        }

        bool RailEdge(Entity edge)
        {
            if (!Live<Edge>(edge) || !Live<Curve>(edge) || !Movable(edge) || !EntityManager.HasBuffer<SubLane>(edge))
                return false;
            var list = EntityManager.GetBuffer<SubLane>(edge, true);
            foreach (var sub in list)
                if (Live<TrackLane>(sub.m_SubLane))
                    return true;
            return false;
        }

        // Distance along the horizontal projection determines the grade, including on bends.
        internal static float Run(Bezier4x3 curve)
        {
            curve.a.y = curve.b.y = curve.c.y = curve.d.y = 0;
            return MathUtils.Length(curve);
        }

        internal static Curve Ramp(Bezier4x3 shape, float start, float end)
        {
            float length = Run(shape);
            float grade = (end - start) / math.max(0.001f, length);
            shape.a.y = start;
            shape.d.y = end;
            shape.b.y = start + grade * math.distance(shape.a.xz, shape.b.xz);
            shape.c.y = end - grade * math.distance(shape.c.xz, shape.d.xz);
            return WithShape(shape);
        }

        static bool Connects(NodeEdit node, Entity a, Entity b)
        {
            return node.left == a && node.right == b || node.left == b && node.right == a;
        }

        bool Matches(Plan p, bool applied, Dictionary<Entity, Edit> priorCurves = null, Dictionary<Entity, NodeEdit> priorNodes = null)
        {
            foreach (NodeEdit node in p.nodes)
            {
                if (!Live<Node>(node.node) || !Movable(node.node) || !EntityManager.HasBuffer<ConnectedEdge>(node.node))
                    return false;
                var edges = EntityManager.GetBuffer<ConnectedEdge>(node.node, true);
                if (edges.Length != 2 || !Connects(node, edges[0].m_Edge, edges[1].m_Edge))
                    return false;
                NodeEdit priorNode = null;
                if (priorNodes != null) priorNodes.TryGetValue(node.node, out priorNode);
                float3 position = priorNode == null ? EntityManager.GetComponentData<Node>(node.node).m_Position : priorNode.before;
                if (!Near(position, applied ? node.after : node.before))
                    return false;
                if (node.elevated != EntityManager.HasComponent<Elevation>(node.node))
                    return false;
                if (node.elevated)
                {
                    float2 elevation = priorNode == null ? EntityManager.GetComponentData<Elevation>(node.node).m_Elevation : priorNode.elevation;
                    if (math.distance(elevation, node.elevation + (applied ? node.after.y - node.before.y : 0)) > 0.001f) return false;
                }
            }
            foreach (var anchor in p.anchors)
            {
                if (!Live<Node>(anchor.Key)) return false;
                NodeEdit prior;
                float3 position = priorNodes != null && priorNodes.TryGetValue(anchor.Key, out prior) ?
                    prior.before : EntityManager.GetComponentData<Node>(anchor.Key).m_Position;
                if (!Near(position, anchor.Value)) return false;
            }

            foreach (var edit in p.edits)
            {
                if (!Live<Curve>(edit.entity) || (edit.IsLane ? !IsLaneOf(edit, edit.entity) : !RailEdge(edit.entity)))
                    return false;
                Edit prior = null;
                if (priorCurves != null) priorCurves.TryGetValue(edit.entity, out prior);
                if (!edit.IsLane)
                {
                    var edge = EntityManager.GetComponentData<Edge>(edit.entity);
                    if (edge.m_Start != edit.start || edge.m_End != edit.end) return false;
                    if (EntityManager.HasComponent<Elevation>(edit.entity) != edit.elevated) return false;
                    if (edit.elevated)
                    {
                        float2 elevation = prior == null ? EntityManager.GetComponentData<Elevation>(edit.entity).m_Elevation : prior.elevationBefore;
                        if (math.distance(elevation, applied ? edit.elevationAfter : edit.elevationBefore) > 0.001f) return false;
                    }
                }
                Curve current = prior == null ? EntityManager.GetComponentData<Curve>(edit.entity) : prior.before;
                if (!Same(current.m_Bezier, (applied ? edit.after : edit.before).m_Bezier))
                    return false;
            }

            return true;
        }

        static bool SameOffer(Plan a, Plan b)
        {
            if (a == null || b == null || a.nodes.Count != b.nodes.Count || a.edits.Count != b.edits.Count)
                return false;
            foreach (NodeEdit node in a.nodes)
                if (!b.nodes.Exists(x => x.node == node.node && Connects(x, node.left, node.right) &&
                    Near(x.before, node.before) && Near(x.after, node.after))) return false;
            foreach (var e in a.edits)
                if (!b.edits.Exists(x => x.entity == e.entity && Same(x.before.m_Bezier, e.before.m_Bezier) && Same(x.after.m_Bezier, e.after.m_Bezier)))
                    return false;
            return true;
        }

        void Repair(int version, int index)
        {
            if (BatchRunning || offered == null || version != generation || version != offeredVersion || index != offeredIndex || index < 0 || index >= results.Count || requested || settleFrames > 0)
                return;
            Plan p = offered;
            offered = null;
            var row = results[index];
            string reason;
            Plan fresh = PreparePlan(row, out reason);
            if (!SameOffer(p, fresh) || !Matches(p, false))
            {
                repairMessage = L("선로가 변경되었습니다. 새 검사 결과에서 다시 선택해 주세요.", "The track changed. Select it again from the new scan results.");
                requested = true;
                return;
            }

            CommitRepair(p);
        }

        void CommitRepair(Plan p, bool manualGrade = false)
        {
            ClearManualGradeResult();
            if (manualGrade) StartManualGradeResult(p);
            if (!Apply(p, true))
            {
                ClearManualGradeResult();
                return;
            }
            foreach (var edit in p.edits)
                if (edit.IsLane)
                    savedLanes.Add(edit);
            lastBatch.Clear();
            last = p;
            undoAvailable.Update(true);
            Finish(p, false);
            if (manualGrade) repairMessage = ManualGradeAppliedMessage(p);
        }

        void Undo()
        {
            if (BatchRunning || settleFrames > 0) return;
            if (lastBatch.Count > 0) { UndoBatch(); return; }
            if (last == null)
                return;
            ClearManualGradeResult();
            if (!ResolveUndoLanes(last, null) || !Matches(last, true))
            {
                repairMessage = L("선로가 다시 편집되어 이전 형상으로 되돌릴 수 없습니다.", "The track has been edited again and cannot be restored to its previous shape.");
                last = null;
                undoAvailable.Update(false);
                requested = true;
                return;
            }

            Plan p = last;
            if (!Apply(p, false))
                return;
            foreach (var edit in p.edits)
                savedLanes.Remove(edit);
            last = offered = null;
            undoAvailable.Update(false);
            Finish(p, true);
        }

        bool Apply(Plan p, bool forward)
        {
            int written = 0;
            int nodesWritten = 0;
            try
            {
                foreach (NodeEdit node in p.nodes)
                {
                    nodesWritten++;
                    SetNode(node, forward);
                }

                foreach (var edit in p.edits)
                {
                    written++;
                    WriteCurve(edit, forward);
                }

                Refresh(p);
                return true;
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogException(ex);
                for (int i = written - 1; i >= 0; i--)
                {
                    Edit edit = p.edits[i];
                    WriteCurve(edit, !forward);
                }
                for (int i = nodesWritten - 1; i >= 0; i--) SetNode(p.nodes[i], !forward);

                Refresh(p);
                repairMessage = L("수정 중 오류가 발생해 원래 형상으로 복구했습니다.", "Repair failed. The original geometry was restored.");
                requested = true;
                return false;
            }
        }

        void SetNode(NodeEdit p, bool forward)
        {
            if (p.after.Equals(p.before)) return;
            var node = EntityManager.GetComponentData<Node>(p.node);
            node.m_Position = forward ? p.after : p.before;
            EntityManager.SetComponentData(p.node, node);
            if (p.elevated)
                EntityManager.SetComponentData(p.node, new Elevation(p.elevation + (forward ? p.after.y - p.before.y : 0)));
        }

        bool IsLaneOf(Edit edit, Entity lane)
        {
            return Live<Curve>(lane) && Live<TrackLane>(lane) && Live<Lane>(lane) && EntityManager.GetComponentData<Lane>(lane).Equals(edit.topology) && OwnerOf(lane) == edit.owner && Live<PrefabRef>(lane) && EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab == edit.prefab && Live<NetLaneData>(edit.prefab) && Live<TrackLaneData>(edit.prefab);
        }

        static float RevisedBend(float current, float original, float revised, float cap)
        {
            // Some special lanes and mods set a custom bend value. Change only a
            // value attributable to this curve, preserving any independent override.
            if (math.abs(current - math.min(original, cap)) < 0.00001f)
                return math.min(revised, cap);
            if (math.abs(current - original) < 0.00001f)
                return revised;
            return current;
        }

        void WriteCurve(Edit edit, bool forward)
        {
            EntityManager.SetComponentData(edit.entity, forward ? edit.after : edit.before);
            if (!edit.IsLane)
            {
                if (edit.elevated && !edit.elevationBefore.Equals(edit.elevationAfter))
                    EntityManager.SetComponentData(edit.entity, new Elevation(forward ? edit.elevationAfter : edit.elevationBefore));
                return;
            }
            float width = EntityManager.GetComponentData<NetLaneData>(edit.prefab).m_Width;
            var track = EntityManager.GetComponentData<TrackLane>(edit.entity);
            float original = NetUtils.CalculateCurviness(edit.before, width), revised = NetUtils.CalculateCurviness(edit.after, width);
            if (forward)
            {
                float cap = EntityManager.HasComponent<NodeLane>(edit.entity) ? EntityManager.GetComponentData<TrackLaneData>(edit.prefab).m_MaxCurviness : float.PositiveInfinity;
                edit.oldRailBend = track.m_Curviness;
                track.m_Curviness = edit.newRailBend = RevisedBend(track.m_Curviness, original, revised, cap);
            }
            else if (track.m_Curviness == edit.newRailBend)
                track.m_Curviness = edit.oldRailBend;
            EntityManager.SetComponentData(edit.entity, track);
            if (EntityManager.HasComponent<CarLane>(edit.entity))
            {
                var car = EntityManager.GetComponentData<CarLane>(edit.entity);
                if (forward)
                {
                    edit.oldRoadBend = car.m_Curviness;
                    car.m_Curviness = edit.newRoadBend = RevisedBend(car.m_Curviness, original, revised, float.PositiveInfinity);
                }
                else if (car.m_Curviness == edit.newRoadBend)
                    car.m_Curviness = edit.oldRoadBend;
                EntityManager.SetComponentData(edit.entity, car);
            }
        }

        void Mark(Entity entity)
        {
            if (!IsCurrent(entity))
                return;
            EntityManager.AddComponent<Updated>(entity);
            EntityManager.AddComponent<BatchesUpdated>(entity);
        }

        void Refresh(Plan p)
        {
            foreach (var e in p.edits)
            {
                Mark(e.entity);
                if (e.IsLane)
                    continue;
                var edge = EntityManager.GetComponentData<Edge>(e.entity);
                Mark(edge.m_Start);
                Mark(edge.m_End);
                if (EntityManager.HasComponent<Aggregated>(e.entity))
                    Mark(EntityManager.GetComponentData<Aggregated>(e.entity).m_Aggregate);
            }
        }

        static void TrackRebuild(HashSet<Entity> pending, Edit source)
        {
            pending.Add(source.entity);
            pending.Add(source.start);
            pending.Add(source.end);
        }

        void Finish(Plan p, bool undo)
        {
            offered = null;
            preview.Update("{}");
            bool lane = p.edits[0].IsLane;
            repairMessage = undo ? L("마지막 수정을 되돌렸습니다.", "Undid the last repair.") : lane ? L("주행선 높이를 조정했습니다. 다시 검사한 결과를 확인하세요.", "Lane elevations were adjusted. Review the new scan results.") : L("선로 형상을 수정했습니다. 다시 검사한 결과를 확인하세요.", "Track geometry was repaired. Review the new scan results.");
            if (!lane)
            {
                foreach (Edit edit in p.edits) TrackRebuild(settling, edit);
                settleFrames = 1;
                preview.Update(JsonConvert.SerializeObject(new { version = generation, index = offeredIndex, enabled = false, text = L("선로를 다시 생성하는 중입니다.", "Rebuilding the track.") }));
            }
            else
                requested = true;
        }

        void UpdateRepairs()
        {
            if (BatchRunning) { TickBatch(); return; }
            if (settleFrames > 0)
            {
                // The game's modification phase rebuilds the node and edge lanes after the UI command.
                settling.RemoveWhere(e => !Live<Updated>(e));
                if (settling.Count != 0)
                {
                    if (settleFrames < 180 && ++settleFrames == 180)
                        repairMessage += L(" 게임을 재생하면 선로 재생성이 끝난 뒤 다시 검사합니다.", " Resume the simulation to rescan after the tracks are rebuilt.");
                    return;
                }
                settleFrames = 0;
                nextCheck = 0;
                if (manualGradeResult == null) requested = true;
            }

            if (savedLanes.Count == 0 || UnityEngine.Time.unscaledTime < nextCheck)
                return;
            nextCheck = UnityEngine.Time.unscaledTime + 2f;
            ReplaySavedLanes();
        }

        void ReplaySavedLanes()
        {
            savedLanes.RemoveAll(e => !IsCurrent(e.owner));
            foreach (var edit in savedLanes)
                RestoreRegenerated(edit);
        }

        void RestoreRegenerated(Edit edit)
        {
            if (IsBuildingOwned(edit.owner)) return;
            if (IsLaneOf(edit, edit.entity) && RestoreIfMatch(edit, edit.entity))
                return;
            if (!EntityManager.HasBuffer<SubLane>(edit.owner))
                return;
            var list = EntityManager.GetBuffer<SubLane>(edit.owner, true);
            for (int i = 0; i < list.Length; i++)
            {
                Entity lane = list[i].m_SubLane;
                if (IsLaneOf(edit, lane) && RestoreIfMatch(edit, lane))
                    return;
            }
        }

        bool RestoreIfMatch(Edit edit, Entity entity)
        {
            if (IsBuildingTrack(entity)) return false;
            var shape = EntityManager.GetComponentData<Curve>(entity).m_Bezier;
            if (Same(shape, edit.after.m_Bezier))
            {
                edit.entity = entity;
                return true;
            }

            if (!Same(shape, edit.before.m_Bezier))
                return false;
            edit.entity = entity;
            WriteCurve(edit, true);
            Mark(entity);
            return true;
        }

        public void Serialize<TWriter>(TWriter writer)
            where TWriter : IWriter
        {
            // Legacy saves start directly with a nonnegative repaired-lane count.
            bool hasLineSpeedRules = lineSpeedRules.Count != 0 || lineLaneLimits.Count != 0;
            writer.Write(hasLineSpeedRules ? -3 : -2);
            writer.Write(savedLanes.Count);
            foreach (var e in savedLanes)
            {
                writer.Write(e.owner);
                writer.Write(e.prefab);
                writer.Write(e.topology);
                writer.Write(e.before.m_Bezier);
                writer.Write(e.after.m_Bezier);
            }
            WriteSpeedOverrides(writer);
            WriteCrossovers(writer);
            if (hasLineSpeedRules) WriteLineSpeedRules(writer);
        }

        public void Deserialize<TReader>(TReader reader)
            where TReader : IReader
        {
            savedLanes.Clear();
            int count;
            reader.Read(out count);
            bool hasLineSpeedRules = count == -3;
            bool hasCrossovers = count == -2 || hasLineSpeedRules;
            bool hasSpeedOverrides = count == -1 || hasCrossovers;
            if (hasSpeedOverrides) reader.Read(out count);
            for (int i = 0; i < count; i++)
            {
                var e = new Edit();
                reader.Read(out e.owner);
                reader.Read(out e.prefab);
                reader.Read(out e.topology);
                Bezier4x3 before, after;
                reader.Read(out before);
                reader.Read(out after);
                e.before = WithShape(before);
                e.after = WithShape(after);
                savedLanes.Add(e);
            }
            if (hasSpeedOverrides) ReadSpeedOverrides(reader);
            else ClearSpeedControlSession();
            if (hasCrossovers) ReadCrossovers(reader);
            else ResetCrossovers();
            if (hasLineSpeedRules) ReadLineSpeedRules(reader);
            else ClearLineSpeedRules();
        }

        public void SetDefaults(Context context)
        {
            savedLanes.Clear();
            ClearSpeedControlSession();
            ClearLineSpeedRules();
        }
    }
}
