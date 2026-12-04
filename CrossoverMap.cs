using System.Collections.Generic;
using Colossal.Mathematics;
using Colossal.UI.Binding;
using Game.Net;
using Game.Rendering;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using TrackLane = Game.Net.TrackLane;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        struct CrossoverMark
        {
            public Entity lane;
            public Bezier4x3 curve;
            public float3 center;
        }

        const TrackTypes MapRails = TrackTypes.Tram | TrackTypes.Train | TrackTypes.Subway;
        static readonly Color CrossoverColor = new Color(0.84f, 0.43f, 1f);
        readonly List<CrossoverMark> mappedCrossovers = new List<CrossoverMark>();
        readonly List<CrossoverMark> onScreenCrossovers = new List<CrossoverMark>();
        Matrix4x4 crossoverClip;
        bool crossoverViewDirty;
        TrackTypes crossoverMapFilter;
        Entity focusedCrossover;
        ValueBinding<int> crossoverMapCount, crossoverMapOrdinal;

        void SetupCrossoverMap()
        {
            // A negative count closes the layer, including when switching cities.
            AddBinding(crossoverMapCount = new ValueBinding<int>(Group, "crossoverMapCount", -1));
            AddBinding(crossoverMapOrdinal = new ValueBinding<int>(Group, "crossoverMapOrdinal", 0));
            AddBinding(new TriggerBinding<string>(Group, "showCrossoverMap", ShowCrossoverMap));
            AddBinding(new TriggerBinding<int>(Group, "locateCrossover", LocateCrossover));
        }

        static TrackTypes CrossoverMapRails(string filter)
        {
            switch (filter)
            {
                case "all": return MapRails;
                case "tram": return TrackTypes.Tram;
                case "train": return TrackTypes.Train;
                case "subway": return TrackTypes.Subway;
                default: return TrackTypes.None;
            }
        }

        void ShowCrossoverMap(string filter)
        {
            var rails = crossoverEnabled ? CrossoverMapRails(filter) : TrackTypes.None;
            if (rails == crossoverMapFilter) return;
            crossoverMapFilter = rails;
            focusedCrossover = Entity.Null;
            RefreshCrossoverMap();
        }

        void RefreshCrossoverMap()
        {
            mappedCrossovers.Clear();
            onScreenCrossovers.Clear();
            crossoverViewDirty = true;
            int ordinal = 0;
            if (crossoverMapFilter != TrackTypes.None)
            {
                foreach (var item in crossoverChanges)
                {
                    Entity lane = item.Key;
                    if (!Live<Curve>(lane) || !Live<TrackLane>(lane) ||
                        EntityManager.GetComponentData<TrackLane>(lane).m_Curviness != item.Value ||
                        (PublicRailTypes(lane) & crossoverMapFilter) == 0) continue;
                    var curve = EntityManager.GetComponentData<Curve>(lane).m_Bezier;
                    mappedCrossovers.Add(new CrossoverMark { lane = lane, curve = curve, center = MathUtils.Position(curve, 0.5f) });
                }
                mappedCrossovers.Sort((a, b) => a.lane.Index.CompareTo(b.lane.Index));
                if (focusedCrossover != Entity.Null)
                    ordinal = mappedCrossovers.FindIndex(IsFocusedCrossover) + 1;
            }
            if (ordinal == 0) focusedCrossover = Entity.Null;
            crossoverMapOrdinal.Update(ordinal);
            crossoverMapCount.Update(crossoverMapFilter == TrackTypes.None ? -1 : mappedCrossovers.Count);
        }

        bool IsFocusedCrossover(CrossoverMark item) => item.lane == focusedCrossover;

        static int CrossoverStep(int current, int direction, int count)
        {
            if (count <= 0) return -1;
            return (current + (direction < 0 ? count - 1 : 1)) % count;
        }

        void LocateCrossover(int direction)
        {
            if (!crossoverEnabled || crossoverMapFilter == TrackTypes.None) return;
            // The network may have been rebuilt since the preceding automatic scan.
            RefreshCrossoverMap();
            if (mappedCrossovers.Count == 0) return;
            var cameras = World.GetOrCreateSystemManaged<CameraUpdateSystem>();
            var camera = cameras.gamePlayController;
            if (camera == null) return;
            int index = mappedCrossovers.FindIndex(IsFocusedCrossover);
            if (index < 0 || direction == 0)
            {
                float nearest = float.PositiveInfinity;
                for (int i = 0; i < mappedCrossovers.Count; i++)
                {
                    float distance = math.distancesq(mappedCrossovers[i].center, (float3)camera.pivot);
                    if (distance < nearest) { nearest = distance; index = i; }
                }
                if (index < 0) return;
            }
            else index = CrossoverStep(index, direction, mappedCrossovers.Count);

            var mark = mappedCrossovers[index];
            focusedCrossover = mark.lane;
            crossoverMapOrdinal.Update(index + 1);
            cameras.activeCameraController = camera;
            camera.pivot = mark.center;
            camera.zoom = 65f;
        }

        bool HasVisibleCrossoverMap(Matrix4x4 clip)
        {
            if (mappedCrossovers.Count == 0) return false;
            if (crossoverViewDirty || !crossoverClip.Equals(clip))
            {
                crossoverClip = clip;
                crossoverViewDirty = false;
                onScreenCrossovers.Clear();
                foreach (var mark in mappedCrossovers)
                    if (CurveMayBeOnScreen(clip, mark.curve)) onScreenCrossovers.Add(mark);
            }
            return onScreenCrossovers.Count != 0;
        }

        void DrawCrossoverMap(OverlayRenderSystem.Buffer buffer, Matrix4x4 clip, float verticalScale)
        {
            foreach (var mark in onScreenCrossovers)
            {
                if (!IsCurrent(mark.lane)) continue;
                bool focused = mark.lane == focusedCrossover;
                float scale = MarkerScale(clip, verticalScale, mark.center);
                float width = math.clamp(scale * 0.23f, 0.65f, 3f);
                buffer.DrawCurve(Outline, CrossoverColor, width * 0.12f, 0, mark.curve, width);
                Ring(buffer, mark.center, scale * 1.35f, CrossoverColor, scale * 0.19f);
                if (focused) Ring(buffer, mark.center, scale * 1.85f, Color.white, scale * 0.09f);
            }
        }

        // A Bezier stays inside its control-point hull. An entire lane is outside only if
        // all four points share a clipping plane; crossings at the viewport edge stay visible.
        static bool CurveMayBeOnScreen(Matrix4x4 clip, Bezier4x3 curve)
        {
            int outside = ClipMask(clip, curve.a);
            outside &= ClipMask(clip, curve.d);
            return outside == 0 || (outside & ClipMask(clip, curve.b) & ClipMask(clip, curve.c)) == 0;
        }

        static int ClipMask(Matrix4x4 clip, float3 p)
        {
            var v = clip * new Vector4(p.x, p.y, p.z, 1f);
            float edge = v.w * 1.12f;
            return (v.w <= 0f ? 1 : 0) | (v.x < -edge ? 2 : 0) | (v.x > edge ? 4 : 0)
                | (v.y < -edge ? 8 : 0) | (v.y > edge ? 16 : 0);
        }
    }
}
