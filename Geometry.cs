using System;
using Colossal.Mathematics;
using Unity.Mathematics;

namespace RailInspector
{
    internal struct Peak
    {
        public float Value;
        public float3 Position;

        public void Consider(float value, float3 position)
        {
            if (value > Value) { Value = value; Position = position; }
        }
    }

    internal struct Profile
    {
        public Peak Grade, GradeChange, Curvature;
        // Both endpoint vectors point from the joint into this lane.
        public float3 StartDirection, EndDirection;
    }

    internal static class Geometry
    {
        public static Profile Measure(Bezier4x3 curve, float length)
        {
            int steps = math.clamp((int)math.ceil(length / 4f), 4, 512);
            var result = new Profile();
            float3 previous = curve.a;
            float3 lastDelta = default(float3);
            for (int i = 1; i <= steps; i++)
            {
                float3 point = MathUtils.Position(curve, i / (float)steps);
                float3 delta = point - previous;
                if (math.lengthsq(delta) < 0.000001f) continue;
                float run = math.length(delta.xz);
                result.Grade.Consider(math.abs(Grade(delta)), (point + previous) * 0.5f);
                if (math.lengthsq(lastDelta) > 0)
                {
                    result.GradeChange.Consider(math.abs(Grade(delta) - Grade(lastDelta)), previous);
                    float angle = Angle(lastDelta.xz, delta.xz);
                    float span = 0.5f * (run + math.length(lastDelta.xz));
                    if (span > 0.01f) result.Curvature.Consider(angle / span, previous);
                }
                previous = point;
                lastDelta = delta;
            }
            result.StartDirection = EndpointDirection(curve.a, curve.b, curve.c, curve.d);
            result.EndDirection = EndpointDirection(curve.d, curve.c, curve.b, curve.a);
            return result;
        }

        // Repeated control points use the first nonzero derivative of the cubic.
        internal static float3 EndpointDirection(float3 end, float3 near, float3 far, float3 opposite)
        {
            if (!near.Equals(end)) return near - end;
            if (!far.Equals(end)) return far - end;
            return opposite - end;
        }

        public static float Grade(float3 direction)
        {
            return 100f * direction.y / math.max(0.01f, math.length(direction.xz));
        }

        public static float Angle(float2 a, float2 b)
        {
            return math.atan2(math.abs(a.x * b.y - a.y * b.x), math.dot(a, b));
        }

        public static bool ThroughJoint(float3 a, float3 b)
        {
            return math.dot(a.xz, b.xz) < 0f;
        }
    }
}
