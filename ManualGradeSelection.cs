using System.Collections.Generic;
using Colossal.UI.Binding;
using Game.Net;
using Game.Prefabs;
using Game.Rendering;
using Game.Tools;
using Newtonsoft.Json;
using Unity.Entities;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        struct GradeExtension
        {
            public Entity node, edge;
            public int side;
        }

        ValueBinding<string> manualGrade, manualGradeTargets;
        readonly List<Entity> manualNodes = new List<Entity>();
        readonly List<Entity> manualEdges = new List<Entity>();
        readonly List<GradeExtension> manualOptions = new List<GradeExtension>();
        readonly List<NodeLabel> manualProjected = new List<NodeLabel>(), manualPublished = new List<NodeLabel>();
        int manualIndex = -1, manualGeneration, manualRevision;
        Entity manualSeedStart, manualSeedEnd;
        TrackTypes manualTypes;
        Plan manualOffer;
        string manualPrediction;
        bool ManualGradeActive { get { return manualIndex >= 0 && manualGeneration == generation; } }

        void SetupManualGrade()
        {
            SetupRouteSpeed();
            AddBinding(manualGrade = new ValueBinding<string>(Group, "manualGrade", "{}"));
            AddBinding(manualGradeTargets = new ValueBinding<string>(Group, "manualGradeTargets", "[]"));
            AddBinding(new TriggerBinding<int, int, int>(Group, "beginManualGrade", BeginManualGrade));
            AddBinding(new TriggerBinding<int, int, int>(Group, "extendManualGrade", ExtendManualGrade));
            AddBinding(new TriggerBinding<int, int, int>(Group, "trimManualGrade", TrimManualGrade));
            AddBinding(new TriggerBinding<int, int>(Group, "applyManualGrade", ApplyManualGrade));
            AddBinding(new TriggerBinding<int>(Group, "cancelManualGrade", version => {
                if (version == manualGeneration) ClearManualGrade();
            }));
        }

        void ClearManualGrade()
        {
            if (manualIndex < 0) return;
            manualIndex = -1;
            manualOffer = null;
            manualPrediction = null;
            manualNodes.Clear();
            manualEdges.Clear();
            manualOptions.Clear();
            manualPublished.Clear();
            ClearRouteSpeed();
            manualGrade.Update("{}");
            manualGradeTargets.Update("[]");
        }

        bool CurrentManualFinding(int version, int index)
        {
            if (version != generation || offeredVersion != version || offeredIndex != index ||
                index < 0 || index >= results.Count || requested || settleFrames > 0 || BatchRunning) return false;
            var row = results[index];
            return !IsScheduledStop(row) && Live<Curve>(row.entity) && !IsBuildingTrack(row.entity) &&
                (row.neighbor == Entity.Null || Live<Curve>(row.neighbor) && !IsBuildingTrack(row.neighbor));
        }

        bool CurrentManualCommand(int version, int revision)
        {
            return ManualGradeActive && revision == manualRevision && CurrentManualFinding(version, manualIndex);
        }

        void BeginManualGrade(int version, int index, int chosenNode)
        {
            if (!CurrentManualFinding(version, index)) return;
            var row = results[index];
            Entity chosen = Entity.Null;
            if (chosenNode != 0)
            {
                foreach (var node in MarkerNodes(row))
                    if (node.Index == chosenNode) chosen = node;
                if (chosen == Entity.Null) return;
            }
            ClearManualGrade();
            manualIndex = index;
            manualGeneration = version;
            manualTypes = row.types;
            manualSeedStart = manualSeedEnd = Entity.Null;
            Entity a = OwnerOf(row.entity), b = OwnerOf(row.neighbor);
            Entity joint = Live<Node>(a) ? a : Live<Node>(b) ? b : Entity.Null;
            if (a != b && Live<Edge>(a) && Live<Edge>(b))
                joint = CommonGradeNode(EntityManager.GetComponentData<Edge>(a), EntityManager.GetComponentData<Edge>(b), row.position);

            if (joint != Entity.Null)
            {
                // At an actual fork the user's first extension picks the approach. A branched
                // node may anchor the route but may never become a moved interior node.
                manualNodes.Add(joint);
                manualSeedStart = manualSeedEnd = joint;
                CollectManualOptions();
                if (CanExtendThrough(joint) && manualOptions.Count == 2 &&
                    manualOptions[0].node != manualOptions[1].node)
                {
                    var left = manualOptions[0];
                    AddManualEnd(left.node, left.edge, -1);
                    var right = manualOptions[1];
                    AddManualEnd(right.node, right.edge, 1);
                }
            }
            else if (!(a != b && Live<Edge>(a) && Live<Edge>(b)))
            {
                var edge = ReadGradeEdge(Live<Edge>(a) ? a : b, manualTypes);
                if (edge != null)
                {
                    // The selected approach is presented as the end of the ordered route.
                    manualSeedEnd = chosen == edge.ends.m_Start ? edge.ends.m_Start : edge.ends.m_End;
                    manualSeedStart = edge.Other(manualSeedEnd);
                    manualNodes.Add(manualSeedStart);
                    AddManualEnd(manualSeedEnd, edge.id, 1);
                    if (chosen != Entity.Null)
                    {
                        CollectManualOptions();
                        foreach (var next in manualOptions)
                            if (next.side == 1) { AddManualEnd(next.node, next.edge, 1); break; }
                    }
                }
            }
            if (manualNodes.Count > 0)
            {
                // Entering node selection hands map clicks back from drawing tools.
                if (pickTools == null) pickTools = World.GetOrCreateSystemManaged<ToolSystem>();
                if (!(pickTools.activeTool is DefaultToolSystem))
                    pickTools.activeTool = World.GetOrCreateSystemManaged<DefaultToolSystem>();
            }
            RefreshManualGrade();
        }

        bool CanExtendThrough(Entity node)
        {
            return Live<Node>(node) && Movable(node) && EntityManager.HasBuffer<ConnectedEdge>(node) &&
                EntityManager.GetBuffer<ConnectedEdge>(node, true).Length == 2;
        }

        void CollectManualOptions()
        {
            manualOptions.Clear();
            if (manualNodes.Count == 0) return;
            if (manualEdges.Count == 0) AddManualOptions(manualNodes[0], 1);
            else
            {
                AddManualOptions(manualNodes[0], -1);
                AddManualOptions(manualNodes[manualNodes.Count - 1], 1);
            }
        }

        void AddManualOptions(Entity end, int side)
        {
            if (!Live<Node>(end) || !EntityManager.HasBuffer<ConnectedEdge>(end) ||
                manualEdges.Count > 0 && !CanExtendThrough(end)) return;
            var connected = EntityManager.GetBuffer<ConnectedEdge>(end, true);
            var ambiguous = new HashSet<Entity>();
            foreach (var link in connected)
            {
                Entity id = link.m_Edge;
                if (manualEdges.Contains(id)) continue;
                var edge = ReadGradeEdge(id, manualTypes);
                if (edge == null || edge.ends.m_Start != end && edge.ends.m_End != end) continue;
                Entity next = edge.Other(end);
                if (manualNodes.Contains(next) || ambiguous.Contains(next)) continue;
                // Parallel edges with identical end nodes cannot be distinguished by a node click.
                int duplicate = manualOptions.FindIndex(x => x.side == side && x.node == next);
                if (duplicate >= 0)
                {
                    manualOptions.RemoveAt(duplicate);
                    ambiguous.Add(next);
                }
                else manualOptions.Add(new GradeExtension { node = next, edge = id, side = side });
            }
        }

        void AddManualEnd(Entity node, Entity edge, int side)
        {
            if (side < 0) { manualNodes.Insert(0, node); manualEdges.Insert(0, edge); }
            else { manualNodes.Add(node); manualEdges.Add(edge); }
        }

        void ExtendManualGrade(int version, int revision, int signedId)
        {
            if (!CurrentManualCommand(version, revision)) return;
            int id = signedId < 0 ? -signedId : signedId;
            int side = signedId < 0 ? -1 : 1;
            int index = manualOptions.FindIndex(x => x.node.Index == id && x.side == side);
            if (index < 0 && signedId > 0) index = manualOptions.FindIndex(x => x.node.Index == id);
            if (index < 0) return;
            var selected = manualOptions[index];
            CollectManualOptions();
            if (manualOptions.Exists(x => x.edge == selected.edge && x.node == selected.node && x.side == selected.side))
                AddManualEnd(selected.node, selected.edge, selected.side);
            RefreshManualGrade();
        }

        bool CanTrimManual(int side)
        {
            if (manualEdges.Count == 0) return false;
            Entity node = side < 0 ? manualNodes[0] : manualNodes[manualNodes.Count - 1];
            return node != manualSeedStart && node != manualSeedEnd;
        }

        void TrimManualGrade(int version, int revision, int side)
        {
            if (!CurrentManualCommand(version, revision) || (side != -1 && side != 1) || !CanTrimManual(side)) return;
            manualNodes.RemoveAt(side < 0 ? 0 : manualNodes.Count - 1);
            manualEdges.RemoveAt(side < 0 ? 0 : manualEdges.Count - 1);
            RefreshManualGrade();
        }

        Plan MakeManualOffer(out string detail)
        {
            if (manualEdges.Count == 0)
            {
                detail = manualNodes.Count == 0 ? L("이 위치에서 편집 가능한 연결 선로를 찾지 못했습니다.", "No editable connecting tracks were found here.") :
                    manualOptions.Count > 0 ? L("경사를 맞출 방향의 다음 노드를 선택하세요.", "Select the next node in the direction you want to grade.") : L("이 노드에서 연결할 수 있는 일반 선로가 없습니다.", "No ordinary track can be added at this node.");
                return null;
            }
            var plan = PlanManualGrade(manualNodes, manualEdges, manualTypes, out detail);
            if (plan == null) return null;
            string reason;
            if (PrepareSourceEdits(plan, true, out reason) == null) { detail = reason; return null; }
            return plan;
        }

        void RefreshManualGrade(string notice = null)
        {
            CollectManualOptions();
            manualOffer = MakeManualOffer(out manualPrediction);
            var nodes = new List<object>();
            foreach (Entity node in manualNodes)
            {
                if (!Live<Node>(node)) continue;
                float y = EntityManager.GetComponentData<Node>(node).m_Position.y;
                var edit = manualOffer == null ? null : manualOffer.nodes.Find(x => x.node == node);
                nodes.Add(new { id = node.Index, y, afterY = edit == null ? y : edit.after.y });
            }
            var options = new List<object>();
            foreach (var option in manualOptions)
                options.Add(new { id = option.node.Index, y = EntityManager.GetComponentData<Node>(option.node).m_Position.y, option.side });
            float lengthMeters = 0f;
            foreach (var edge in manualEdges)
                if (Live<Curve>(edge)) lengthMeters += Run(EntityManager.GetComponentData<Curve>(edge).m_Bezier);
            manualGrade.Update(JsonConvert.SerializeObject(new {
                version = manualGeneration, index = manualIndex, revision = ++manualRevision, nodes, options, lengthMeters,
                enabled = manualOffer != null, detail = notice == null ? manualPrediction : notice + " " + manualPrediction,
                canTrimStart = CanTrimManual(-1), canTrimEnd = CanTrimManual(1)
            }));
            PreviewRouteSpeed();
            UpdateManualGradeTargets();
        }

        void ApplyManualGrade(int version, int revision)
        {
            if (!CurrentManualCommand(version, revision) || manualOffer == null) return;
            var fresh = MakeManualOffer(out string detail);
            if (!SameOffer(manualOffer, fresh) || !Matches(manualOffer, false) || detail != manualPrediction)
            {
                RefreshManualGrade(L("선로가 바뀌어 미리보기를 갱신했습니다.", "The track changed. The preview has been refreshed."));
                return;
            }
            var plan = manualOffer;
            ClearManualGrade();
            CommitRepair(plan, true);
        }

        void ProjectManualNode(Entity node, UnityEngine.Camera camera)
        {
            if (!Live<Node>(node)) return;
            var point = camera.WorldToViewportPoint(EntityManager.GetComponentData<Node>(node).m_Position);
            if (TryProjectNode(node.Index, point, camera.rect, out var label)) manualProjected.Add(label);
        }

        void UpdateManualGradeTargets()
        {
            if (manualIndex < 0) return;
            if (!CurrentManualFinding(manualGeneration, manualIndex))
            {
                ClearManualGrade();
                return;
            }
            if (pickCameras == null) pickCameras = World.GetOrCreateSystemManaged<CameraUpdateSystem>();
            if (pickTools == null) pickTools = World.GetOrCreateSystemManaged<ToolSystem>();
            var camera = pickCameras.activeCamera;
            manualProjected.Clear();
            if (camera != null && (pickTools.activeTool == null || pickTools.activeTool is DefaultToolSystem))
            {
                foreach (var node in manualNodes) ProjectManualNode(node, camera);
                for (int i = 0; i < manualOptions.Count; i++)
                {
                    var option = manualOptions[i];
                    if (i > 0 && manualOptions[i-1].node == option.node) continue;
                    ProjectManualNode(option.node, camera);
                }
            }
            if (manualProjected.Count == manualPublished.Count)
            {
                int i = 0;
                while (i < manualProjected.Count && manualProjected[i].id == manualPublished[i].id &&
                    manualProjected[i].x == manualPublished[i].x && manualProjected[i].y == manualPublished[i].y) i++;
                if (i == manualProjected.Count) return;
            }
            manualPublished.Clear();
            manualPublished.AddRange(manualProjected);
            manualGradeTargets.Update(JsonConvert.SerializeObject(manualPublished));
        }
    }
}
