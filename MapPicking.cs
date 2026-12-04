using System.Collections.Generic;
using Colossal.Mathematics;
using Colossal.UI.Binding;
using Game.Net;
using Game.Rendering;
using Game.Tools;
using Newtonsoft.Json;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        struct Hit
        {
            public int index, node, x, y;
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public int size, thick;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public int? x2, y2;
        }

        ValueBinding<string> hitTargets, mapPick;
        ToolSystem pickTools;
        CameraUpdateSystem pickCameras;
        readonly List<Hit> hits = new List<Hit>();
        readonly HashSet<(int, int, bool)> pointCells = new HashSet<(int, int, bool)>();
        Matrix4x4 hitMatrix;
        Rect hitRect;
        float nextHitUpdate;
        float3?[] selectedHitNodes = System.Array.Empty<float3?>();
        bool selectedHitFinding;
        int hitVersion = -1, hitSelection = -1, hitFocus = -1, pickSerial;

        void SetupMapPicking()
        {
            AddBinding(hitTargets = new ValueBinding<string>(Group, "hitTargets", "{}"));
            AddBinding(mapPick = new ValueBinding<string>(Group, "mapPick", "{}"));
            AddBinding(new TriggerBinding<int, int, int>(Group, "pickMarker", PickMarker));
        }

        void ClearHitTargets()
        {
            if (hitVersion >= 0) hitTargets.Update("{}");
            hitVersion = -1;
            hits.Clear();
        }

        void PickMarker(int version, int index, int nodeIndex)
        {
            if (ManualGradeActive || version != generation || version != markerGeneration) return;
            var mark = selectedGeometry != null && selectedGeometry.index == index
                ? selectedGeometry : visibleMarks.Find(item => item.index == index);
            if (mark == null || (selectedGeometry != null && selectedGeometry != mark)) return;
            Finding row = mark.row;
            bool current = IsCurrent(row.entity) && (row.neighbor == Entity.Null || IsCurrent(row.neighbor));
            if (current && !IsScheduledStop(row) && (IsBuildingTrack(row.entity) || IsBuildingTrack(row.neighbor))) return;
            if (!current && (selectedGeometry != mark || nodeIndex == 0)) { requested = true; return; }

            Entity target = Entity.Null;
            foreach (Entity candidate in mark.nodes)
            {
                if (!Live<Node>(candidate) || (nodeIndex != 0 && candidate.Index != nodeIndex)) continue;
                // The candidates are ordered by physical distance to the reported defect.
                target = candidate;
                break;
            }
            if (nodeIndex != 0 && target == Entity.Null) return;
            selectedMark = index;
            selectedGeometry = mark;
            if (target != Entity.Null) SelectGameNode(target);
            else ReleaseFocusedNode();
            if (current) Preview(version, index, row);
            mapPick.Update(JsonConvert.SerializeObject(new { version, index, node = target.Index, serial = ++pickSerial }));
        }

        void UpdateHitTargets()
        {
            if (ManualGradeActive)
            {
                ClearHitTargets();
                return;
            }
            if (focusedNode != Entity.Null && pickTools != null &&
                (pickTools.selected != focusedNode || !Live<Node>(focusedNode)))
            {
                ReleaseFocusedNode();
                if (markerGeneration == generation && selectedMark >= 0)
                    mapPick.Update(JsonConvert.SerializeObject(new { version = generation, index = selectedMark, node = 0, serial = ++pickSerial }));
            }
            if (markerGeneration != generation || visibleMarks.Count == 0)
            {
                ClearHitTargets();
                return;
            }
            if (pickTools == null) pickTools = World.GetOrCreateSystemManaged<ToolSystem>();
            if (pickCameras == null) pickCameras = World.GetOrCreateSystemManaged<CameraUpdateSystem>();
            Camera camera = pickCameras.activeCamera;
            // A drawing or manipulation tool needs the map's press/drag for its own work.
            if (camera == null || (pickTools.activeTool != null && !(pickTools.activeTool is DefaultToolSystem)))
            {
                ClearHitTargets();
                return;
            }
            bool changed = hitVersion != generation || hitSelection != selectedMark || hitFocus != focusedNode.Index;
            if (!changed && UnityEngine.Time.unscaledTime < nextHitUpdate) return;
            nextHitUpdate = UnityEngine.Time.unscaledTime + 0.05f;
            Matrix4x4 clip = camera.projectionMatrix * camera.worldToCameraMatrix;
            if (selectedGeometry != null)
            {
                bool showFinding = focusedNode == Entity.Null && IsCurrent(selectedGeometry.row.entity);
                changed |= showFinding != selectedHitFinding;
                selectedHitFinding = showFinding;
                var nodes = selectedGeometry.nodes;
                if (selectedHitNodes.Length != nodes.Length)
                {
                    selectedHitNodes = new float3?[nodes.Length];
                    changed = true;
                }
                for (int i = 0; i < nodes.Length; i++)
                {
                    Entity node = nodes[i];
                    float3? position = node != focusedNode && Live<Node>(node) ?
                        EntityManager.GetComponentData<Node>(node).m_Position : (float3?)null;
                    if (System.Nullable.Equals(selectedHitNodes[i], position)) continue;
                    selectedHitNodes[i] = position;
                    changed = true;
                }
            }
            if (!changed && hitRect.Equals(camera.rect) && hitMatrix.Equals(clip)) return;
            hitVersion = generation;
            hitSelection = selectedMark;
            hitFocus = focusedNode.Index;
            hitMatrix = clip;
            hitRect = camera.rect;
            pointCells.Clear();
            hits.Clear();

            if (selectedGeometry != null)
            {
                if (selectedHitFinding) AddFindingHits(selectedGeometry);
                for (int i = 0; i < selectedHitNodes.Length; i++)
                    if (selectedHitNodes[i].HasValue)
                        AddPointHit(selectedGeometry.index, selectedGeometry.nodes[i].Index, selectedHitNodes[i].Value, 425);
            }
            else
            {
                foreach (var mark in visibleMarks)
                    if (OnScreen(clip, mark.row.DisplayPosition) && IsCurrent(mark.row.entity)) AddFindingHits(mark);
                foreach (var pair in visibleNodes)
                    if (OnScreen(clip, pair.Value) && Live<Node>(pair.Key))
                        AddPointHit(nodeFindings[pair.Key].index, pair.Key.Index, pair.Value, 140);
            }
            hitTargets.Update(JsonConvert.SerializeObject(new { version = generation, items = hits }));
        }

        void AddFindingHits(MapMark mark)
        {
            foreach (var span in mark.spans) AddSpanHits(mark.index, span, 0);
            AddPointHit(mark.index, 0, mark.row.DisplayPosition, mark == selectedGeometry ? 320 : 165);
        }

        bool ProjectHit(float3 position, out float2 screen)
        {
            Vector4 p = hitMatrix * new Vector4(position.x, position.y, position.z, 1);
            screen = default(float2);
            if (p.w <= 0.001f || p.z < -p.w) return false;
            float x = 0.5f + 0.5f * p.x / p.w, y = 0.5f + 0.5f * p.y / p.w;
            screen = new float2(hitRect.x + x * hitRect.width, 1f - hitRect.y - y * hitRect.height) * 10000f;
            return math.all(math.isfinite(screen));
        }

        void AddPointHit(int index, int node, float3 position, int size)
        {
            if (!ProjectHit(position, out var p) || math.any(p < 0f) || math.any(p > 10000f)) return;
            // Overlaid markers can share a screen pixel (e.g. the two lanes of a distant track).
            if (!pointCells.Add(((int)(p.x / 5), (int)(p.y / 5), node != 0))) return;
            hits.Add(new Hit { index = index, node = node, x = (int)math.round(p.x), y = (int)math.round(p.y), size = size });
        }

        void AddSpanHits(int index, Bezier4x3 curve, int depth)
        {
            bool endpoints = ProjectHit(curve.a, out var a);
            endpoints &= ProjectHit(curve.d, out var d);
            if (!endpoints && depth >= 4) return;
            if (depth < 4 && (!endpoints || !ProjectHit(curve.b, out var b) || !ProjectHit(curve.c, out var c) ||
                DistanceToChord(b, a, d) > 8f || DistanceToChord(c, a, d) > 8f))
            {
                AddSpanHits(index, MathUtils.Cut(curve, new float2(0f, 0.5f)), depth + 1);
                AddSpanHits(index, MathUtils.Cut(curve, new float2(0.5f, 1f)), depth + 1);
                return;
            }
            // Clip at the viewport to keep near-camera lines from producing huge Cohtml elements.
            if (!ClipToScreen(ref a, ref d) || math.distancesq(a, d) < 16f) return;
            hits.Add(new Hit { index = index, x = (int)math.round(a.x), y = (int)math.round(a.y),
                x2 = (int)math.round(d.x), y2 = (int)math.round(d.y), thick = 85 });
        }

        static float DistanceToChord(float2 point, float2 a, float2 d)
        {
            var delta = d - a;
            float t = math.saturate(math.dot(point - a, delta) / math.max(0.0001f, math.lengthsq(delta)));
            return math.distance(point, a + t * delta);
        }

        static bool ClipToScreen(ref float2 start, ref float2 end)
        {
            float2 delta = end - start;
            float enter = 0, leave = 1;
            for (int axis = 0; axis < 2; axis++)
            {
                float p = start[axis], step = delta[axis];
                if (math.abs(step) < 0.00001f)
                {
                    if (p < 0 || p > 10000) return false;
                    continue;
                }
                float t0 = -p / step, t1 = (10000f - p) / step;
                enter = math.max(enter, math.min(t0, t1));
                leave = math.min(leave, math.max(t0, t1));
                if (leave < enter) return false;
            }
            end = start + leave * delta;
            start += enter * delta;
            return true;
        }
    }
}
