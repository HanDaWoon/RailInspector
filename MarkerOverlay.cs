using System.Collections.Generic;
using Colossal.Mathematics;
using Colossal.UI.Binding;
using Game;
using Game.Net;
using Game.Rendering;
using Game.Tools;
using Newtonsoft.Json;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace RailInspector
{
    public sealed partial class MapMarkerSystem : GameSystemBase
    {
        InspectionSystem inspection;
        OverlayRenderSystem overlay;
        CameraUpdateSystem cameras;

        protected override void OnCreate()
        {
            base.OnCreate();
            inspection = World.GetOrCreateSystemManaged<InspectionSystem>();
            overlay = World.GetOrCreateSystemManaged<OverlayRenderSystem>();
            cameras = World.GetOrCreateSystemManaged<CameraUpdateSystem>();
        }

        protected override void OnUpdate()
        {
            inspection.DrawMarkers(overlay, cameras);
        }
    }

    public sealed partial class InspectionSystem
    {
        sealed class MapMark
        {
            public int index;
            public Finding row;
            public Entity[] nodes;
            public Bezier4x3[] spans;
        }

        readonly List<MapMark> visibleMarks = new List<MapMark>();
        readonly Dictionary<Entity, float3> visibleNodes = new Dictionary<Entity, float3>();
        readonly Dictionary<Entity, MapMark> nodeFindings = new Dictionary<Entity, MapMark>();
        static readonly Color ProblemColor = new Color(1f, 0.20f, 0.13f);
        static readonly Color JunctionColor = new Color(1f, 0.64f, 0.04f);
        static readonly Color OperatingColor = new Color(0.35f, 0.68f, 1f);
        static readonly Color NodeColor = new Color(0.07f, 0.97f, 1f);
        static readonly Color GuideColor = new Color(0.07f, 0.97f, 1f, 0.62f);
        static readonly Color Outline = new Color(0.045f, 0.065f, 0.085f, 0.98f);
        static readonly float2 North = new float2(0f, 1f);
        int markerGeneration = -1, selectedMark = -1;
        Entity focusedNode;
        string markerIndices;
        MapMark selectedGeometry;

        void SetupMarkers()
        {
            AddBinding(new TriggerBinding<int, string, int>(Group, "markers", SetMarkers));
            AddBinding(new TriggerBinding<int, int, int>(Group, "focusNode", FocusNode));
            SetupMapPicking();
        }

        void ResetMarkers()
        {
            ClearManualGrade();
            visibleMarks.Clear();
            visibleNodes.Clear();
            nodeFindings.Clear();
            ClearHitTargets();
            markerIndices = null;
            selectedGeometry = null;
            selectedMark = markerGeneration = -1;
            ReleaseFocusedNode();
        }

        void SetMarkers(int version, string indices, int selected)
        {
            if (version != generation) return;
            if (version != markerGeneration || indices != markerIndices)
            {
                ResetMarkers();
                markerGeneration = version;
                markerIndices = indices;
                int[] visible;
                try { visible = JsonConvert.DeserializeObject<int[]>(indices ?? "[]"); }
                catch (JsonException) { return; }
                if (visible == null) return;
                var seen = new HashSet<int>();
                foreach (int index in visible)
                {
                    if (index < 0 || index >= results.Count || !seen.Add(index)) continue;
                    Finding row = results[index];
                    if (row.pairPrimary.HasValue) continue;
                    var mark = CreateMark(index);
                    if (mark == null) continue;
                    visibleMarks.Add(mark);
                    if (!row.review) continue;
                    foreach (Entity node in mark.nodes)
                    {
                        var position = EntityManager.GetComponentData<Node>(node).m_Position;
                        visibleNodes[node] = position;
                        if (!nodeFindings.TryGetValue(node, out var previous) ||
                            math.distancesq(position, row.position) < math.distancesq(position, previous.row.position))
                            nodeFindings[node] = mark;
                    }
                }
            }
            if (selected != selectedMark)
            {
                ClearManualGrade();
                ReleaseFocusedNode();
                selectedMark = selected;
                selectedGeometry = visibleMarks.Find(mark => mark.index == selected);
                if (selectedGeometry == null && selected >= 0 && selected < results.Count &&
                    results[selected].pairPrimary is int primary && visibleMarks.Exists(mark => mark.index == primary))
                    selectedGeometry = CreateMark(selected);
            }
        }

        MapMark CreateMark(int index)
        {
            Finding row = results[index];
            if (IsScheduledStop(row) ? !IsCurrent(row.entity) : !Live<Curve>(row.entity)) return null;
            Finding displayRow = row.pairPrimary is int primary ? results[primary] : row;
            return new MapMark { index = index, row = row, nodes = MarkerNodes(row), spans = LocalSpans(displayRow) };
        }

        Entity[] MarkerNodes(Finding row)
        {
            if (IsScheduledStop(row)) return System.Array.Empty<Entity>();
            Entity owner = OwnerOf(row.entity), other = OwnerOf(row.neighbor);
            var nodes = new List<Entity>(4);
            if (Live<Node>(owner)) nodes.Add(owner);
            if (other != owner && Live<Node>(other)) nodes.Add(other);
            if (nodes.Count == 0)
            {
                bool hasEdge = Live<Edge>(owner), hasOther = other != owner && Live<Edge>(other);
                if (hasEdge && hasOther)
                {
                    Edge a = EntityManager.GetComponentData<Edge>(owner), b = EntityManager.GetComponentData<Edge>(other);
                    if (TouchesNode(other, b, a.m_Start)) AddNode(nodes, a.m_Start);
                    if (TouchesNode(other, b, a.m_End)) AddNode(nodes, a.m_End);
                    if (TouchesNode(owner, a, b.m_Start)) AddNode(nodes, b.m_Start);
                    if (TouchesNode(owner, a, b.m_End)) AddNode(nodes, b.m_End);
                    // Parallel segments can share two nodes. Resolve the shared node nearest this defect.
                    if (nodes.Count > 1)
                    {
                        nodes.Sort((x, y) => NodeDistance(x, row.position).CompareTo(NodeDistance(y, row.position)));
                        nodes.RemoveRange(1, nodes.Count - 1);
                    }
                }
                else
                {
                    if (hasEdge) AddEdgeEnds(nodes, owner);
                    if (hasOther) AddEdgeEnds(nodes, other);
                }
            }
            nodes.Sort((a, b) => NodeDistance(a, row.position).CompareTo(NodeDistance(b, row.position)));
            return nodes.ToArray();
        }

        bool TouchesNode(Entity owner, Edge edge, Entity node)
        {
            if (node == edge.m_Start || node == edge.m_End) return true;
            // Game.Net.LaneSystem uses ConnectedNode for attachments in the middle of an edge.
            if (!EntityManager.HasBuffer<ConnectedNode>(owner)) return false;
            foreach (var attachment in EntityManager.GetBuffer<ConnectedNode>(owner, true))
                if (attachment.m_Node == node) return true;
            return false;
        }

        void AddEdgeEnds(List<Entity> nodes, Entity owner)
        {
            Edge edge = EntityManager.GetComponentData<Edge>(owner);
            AddNode(nodes, edge.m_Start);
            AddNode(nodes, edge.m_End);
        }

        void AddNode(List<Entity> nodes, Entity node)
        {
            if (Live<Node>(node) && !nodes.Contains(node)) nodes.Add(node);
        }

        float NodeDistance(Entity node, float3 point)
        {
            return math.distancesq(EntityManager.GetComponentData<Node>(node).m_Position, point);
        }

        int[] MarkerNodeIds(Finding row)
        {
            return System.Array.ConvertAll(MarkerNodes(row), node => node.Index);
        }

        IEnumerable<Entity> SelectedMarkerNodes()
        {
            if (markerGeneration != generation || selectedGeometry == null) yield break;
            foreach (Entity node in selectedGeometry.nodes)
                if (Live<Node>(node)) yield return node;
        }

        void FocusNode(int version, int index, int nodeIndex)
        {
            if (version != generation || index < 0 || index >= results.Count) return;
            var nodes = markerGeneration == version && selectedGeometry != null && selectedGeometry.index == index
                ? selectedGeometry.nodes : MarkerNodes(results[index]);
            foreach (Entity node in nodes)
            {
                if (node.Index != nodeIndex || !Live<Node>(node)) continue;
                var cameras = World.GetOrCreateSystemManaged<CameraUpdateSystem>();
                var camera = cameras.gamePlayController;
                if (camera == null) return;
                SelectGameNode(node);
                cameras.activeCameraController = camera;
                camera.pivot = EntityManager.GetComponentData<Node>(node).m_Position;
                camera.zoom = 48f;
                return;
            }
        }

        void SelectGameNode(Entity node)
        {
            focusedNode = node;
            if (pickTools == null) pickTools = World.GetOrCreateSystemManaged<ToolSystem>();
            pickTools.selected = node;
        }

        void ReleaseFocusedNode()
        {
            if (focusedNode != Entity.Null && pickTools != null && pickTools.selected == focusedNode)
                pickTools.selected = Entity.Null;
            focusedNode = Entity.Null;
        }

        Bezier4x3[] LocalSpans(Finding row)
        {
            if (IsScheduledStop(row)) return System.Array.Empty<Bezier4x3>();
            if (row.pairPrimary.HasValue || row.pairOther.HasValue)
            {
                // Both travel lanes share a physical edge. Draw the source centerline
                // once, while node-owned movements can share just the point marker.
                Entity source = OwnerOf(row.entity), next = OwnerOf(row.neighbor);
                if (!Live<Edge>(source) || !Live<Curve>(source))
                    return System.Array.Empty<Bezier4x3>();
                var center = LocalSpan(EntityManager.GetComponentData<Curve>(source), row.DisplayPosition);
                return next != source && Live<Edge>(next) && Live<Curve>(next)
                    ? new[] { center, LocalSpan(EntityManager.GetComponentData<Curve>(next), row.DisplayPosition) }
                    : new[] { center };
            }
            Curve first = EntityManager.GetComponentData<Curve>(row.entity);
            if (row.neighbor == Entity.Null || !Live<Curve>(row.neighbor))
                return new[] { LocalSpan(first, row.position) };
            Curve other = EntityManager.GetComponentData<Curve>(row.neighbor);
            return new[] { LocalSpan(first, row.position), LocalSpan(other, row.position) };
        }

        static Bezier4x3 LocalSpan(Curve curve, float3 location)
        {
            float t;
            MathUtils.Distance(curve.m_Bezier, location, out t);
            if (!math.isfinite(t)) t = 0.5f;
            float reach = 12f / math.max(1f, curve.m_Length);
            return MathUtils.Cut(curve.m_Bezier, math.saturate(new float2(t - reach, t + reach)));
        }

        internal void DrawMarkers(OverlayRenderSystem overlay, CameraUpdateSystem cameras)
        {
            bool hasFindings = markerGeneration == generation && visibleMarks.Count != 0;
            if (!hasFindings && mappedCrossovers.Count == 0) return;
            Camera camera = cameras.activeCamera;
            if (camera == null) return;
            Matrix4x4 clip = camera.projectionMatrix * camera.worldToCameraMatrix;
            bool hasCrossoversInView = HasVisibleCrossoverMap(clip);
            if (!hasFindings && !hasCrossoversInView) return;
            float verticalScale = Mathf.Abs(camera.projectionMatrix.m11);
            // The buffer is consumed immediately after this system in the rendering phase.
            var buffer = overlay.GetBuffer(out var writers);
            writers.Complete();
            if (hasCrossoversInView) DrawCrossoverMap(buffer, clip, verticalScale);
            if (!hasFindings) return;
            if (ManualGradeActive)
            {
                foreach (var edge in manualEdges)
                {
                    if (!Live<Curve>(edge)) continue;
                    var curve = EntityManager.GetComponentData<Curve>(edge).m_Bezier;
                    var width = math.min(2f, MarkerScale(clip, verticalScale, curve.b) * 0.16f);
                    buffer.DrawDashedCurve(GuideColor, curve, width, 4f, 2f);
                }
                if (selectedGeometry != null && IsCurrent(selectedGeometry.row.entity))
                    DrawMark(buffer, selectedGeometry, MarkerScale(clip, verticalScale, selectedGeometry.row.DisplayPosition), true);
                for (int i = 0; i < manualNodes.Count; i++)
                {
                    var node = manualNodes[i];
                    if (!Live<Node>(node)) continue;
                    float3 position = EntityManager.GetComponentData<Node>(node).m_Position;
                    DrawNode(buffer, position, MarkerScale(clip, verticalScale, position), i == 0 || i == manualNodes.Count - 1);
                }
                return;
            }
            if (selectedGeometry != null)
            {
                Finding row = selectedGeometry.row;
                if (IsCurrent(row.entity))
                {
                    // Trace the physical segment to both editable endpoints. For paired
                    // lanes at a junction, the two local spans already identify the turn.
                    if (offered != null && offeredIndex == selectedMark && offeredVersion == generation && IsGradeFinding(row.kind))
                    {
                        float width = math.min(1.1f, MarkerScale(clip, verticalScale, row.position) * 0.11f);
                        foreach (var edit in offered.edits)
                            buffer.DrawDashedCurve(GuideColor, edit.before.m_Bezier, width, 4f, 2f);
                    }
                    else if (row.review && row.neighbor == Entity.Null)
                    {
                        Entity owner = OwnerOf(row.entity);
                        Entity trace = Live<Edge>(owner) && Live<Curve>(owner) ? owner : row.entity;
                        if (Live<Curve>(trace))
                            buffer.DrawDashedCurve(GuideColor, EntityManager.GetComponentData<Curve>(trace).m_Bezier,
                                math.min(1.1f, MarkerScale(clip, verticalScale, row.position) * 0.11f), 4f, 2f);
                    }
                    DrawMark(buffer, selectedGeometry, MarkerScale(clip, verticalScale, row.DisplayPosition), true);
                }
                foreach (Entity node in selectedGeometry.nodes)
                {
                    if (!Live<Node>(node)) continue;
                    float3 position = EntityManager.GetComponentData<Node>(node).m_Position;
                    DrawNode(buffer, position, MarkerScale(clip, verticalScale, position), node == focusedNode);
                }
                return;
            }
            foreach (MapMark mark in visibleMarks)
            {
                if (!OnScreen(clip, mark.row.DisplayPosition)) continue;
                if (IsCurrent(mark.row.entity)) DrawMark(buffer, mark, MarkerScale(clip, verticalScale, mark.row.DisplayPosition), false);
            }
            foreach (var node in visibleNodes)
            {
                if (!OnScreen(clip, node.Value) || !IsCurrent(node.Key)) continue;
                float diameter = MarkerScale(clip, verticalScale, node.Value) * 0.75f;
                Ring(buffer, node.Value, diameter, NodeColor, diameter * 0.20f);
            }
        }

        static bool OnScreen(Matrix4x4 matrix, float3 position)
        {
            Vector4 p = matrix * new Vector4(position.x, position.y, position.z, 1f);
            return p.w > 0f && Mathf.Abs(p.x) < p.w * 1.12f && Mathf.Abs(p.y) < p.w * 1.12f;
        }

        static float MarkerScale(Matrix4x4 clip, float verticalScale, float3 position)
        {
            Vector4 p = clip * new Vector4(position.x, position.y, position.z, 1f);
            return math.clamp((2f * 16f / 1080f) * math.abs(p.w) / math.max(0.001f, verticalScale), 0.035f, 96f);
        }

        static void Ring(OverlayRenderSystem.Buffer buffer, float3 position, float diameter, Color color, float width)
        {
            buffer.DrawCircle(color, Color.clear, width, OverlayRenderSystem.StyleFlags.Projected,
                North, position, diameter);
        }

        static void DrawMark(OverlayRenderSystem.Buffer buffer, MapMark mark, float scale, bool selected)
        {
            float3 center = mark.row.DisplayPosition;
            Color color = !mark.row.review ? OperatingColor : mark.row.junction ? JunctionColor : ProblemColor;
            foreach (Bezier4x3 span in mark.spans)
            {
                float width = selected ? math.min(3.4f, scale * 0.24f) : math.min(2.2f, scale * 0.19f);
                buffer.DrawCurve(Outline, color, width * 0.14f, 0, span, width);
            }
            float diameter = scale * (selected ? 1.7f : 1f);
            Ring(buffer, center, diameter, color, diameter * 0.20f);
            if (selected) Ring(buffer, center, diameter * 1.2f, Color.white, diameter * 0.055f);
        }

        static void DrawNode(OverlayRenderSystem.Buffer buffer, float3 position, float scale, bool focused)
        {
            float diameter = scale * 2.6f;
            Ring(buffer, position, diameter, NodeColor, diameter * 0.13f);
            if (focused) Ring(buffer, position, diameter * 1.19f, Color.white, diameter * 0.06f);
            // Projected crosshairs remain locatable above tunnels. The beacon starts at the true node elevation.
            float3 east = new float3(diameter * 0.72f, 0f, 0f), north = new float3(0f, 0f, diameter * 0.72f);
            buffer.DrawLine(Outline, NodeColor, diameter * 0.01f, OverlayRenderSystem.StyleFlags.Projected,
                new Line3.Segment(position - east, position + east), diameter * 0.075f, new float2(1f));
            buffer.DrawLine(Outline, NodeColor, diameter * 0.01f, OverlayRenderSystem.StyleFlags.Projected,
                new Line3.Segment(position - north, position + north), diameter * 0.075f, new float2(1f));
            buffer.DrawCustomMesh(NodeColor, position, scale * 2.4f, scale * 0.16f, OverlayRenderSystem.CustomMeshType.Cylinder);
        }
    }
}
