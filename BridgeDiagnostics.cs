using Colossal.Mathematics;
using Game.Net;
using Game.Prefabs;
using Game.Vehicles;
using Unity.Mathematics;
using NetCurve = Game.Net.Curve;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        // The train speed calculation reads the stored 3D lane curviness. Keep
        // the vehicle, lane width and speed limit fixed for the two comparisons.
        internal static string SpeedCause(Bezier4x3 shape, TrainData model, float speedLimit, float width,
            float bendCap, float baseline, float recordedSpeed, out float shapeSpeed, out float flatSpeed)
        {
            var curve = WithShape(shape);
            shapeSpeed = ShapeSpeed(curve, model, speedLimit, width, bendCap);
            var flat = shape;
            flat.a.y = flat.b.y = flat.c.y = flat.d.y = 0;
            flatSpeed = ShapeSpeed(WithShape(flat), model, speedLimit, width, bendCap);

            // Some node lanes inherit curviness from a different generated lane.
            // Only attribute the loss to this shape if its speed agrees within
            // 1 km/h and within a tenth of the reported reduction.
            float tolerance = math.min(1f / 3.6f, 0.1f * (baseline - recordedSpeed));
            if (math.abs(shapeSpeed - recordedSpeed) > tolerance) return "주행선 감속값";
            bool straightPlan = IsStraightPlan(shape);
            if (straightPlan)
            {
                // Even near-collinear native tangents can differ after normalization.
                // A straight, constant grade has no vertical bend to correct.
                var axis = math.normalizesafe(shape.d - shape.a);
                float offB = math.length(math.cross(shape.b - shape.a, axis));
                float offC = math.length(math.cross(shape.c - shape.a, axis));
                if (math.max(offB, offC) <= 0.005f) return "주행선 감속값";
            }
            float horizontalLoss = math.max(0f, baseline - flatSpeed);
            float verticalLoss = math.max(0f, flatSpeed - shapeSpeed);
            if (verticalLoss > horizontalLoss) return "수직 굴곡 감속";
            return straightPlan ? "주행선 감속값" : "곡선 감속";
        }

        static float ShapeSpeed(NetCurve shape, TrainData model, float speedLimit, float width, float bendCap)
        {
            float bend = math.min(NetUtils.CalculateCurviness(shape, width), bendCap);
            return math.min(model.m_MaxSpeed, VehicleUtils.GetMaxDriveSpeed(model, speedLimit, bend));
        }

        // Floating-point sampling at city coordinates can give very short
        // straight spans a spurious planar radius. Reject collinear, monotone
        // control polygons, while keeping genuine reversing paths.
        internal static bool IsStraightPlan(Bezier4x3 shape)
        {
            float2 chord = shape.d.xz - shape.a.xz;
            float run = math.length(chord);
            if (run < 0.001f) return false;
            float2 axis = chord / run;
            float2 normal = new float2(-axis.y, axis.x);
            float2 b = shape.b.xz - shape.a.xz, c = shape.c.xz - shape.a.xz;
            const float tolerance = 0.005f; // metres
            float alongB = math.dot(b, axis), alongC = math.dot(c, axis);
            return math.abs(math.dot(b, normal)) <= tolerance && math.abs(math.dot(c, normal)) <= tolerance &&
                alongB >= -tolerance && alongC >= alongB - tolerance && alongC <= run + tolerance;
        }
    }
}
