using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game.Common;
using Game.Net;
using Game.Routes;
using Unity.Entities;
using TrackLane = Game.Net.TrackLane;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        struct LineLaneLimit
        {
            public float original, applied;
        }

        readonly Dictionary<Entity, bool> lineSpeedRules = new Dictionary<Entity, bool>();
        readonly Dictionary<Entity, LineLaneLimit> lineLaneLimits = new Dictionary<Entity, LineLaneLimit>();
        readonly Dictionary<Entity, HashSet<Entity>> lineRuleCoverage = new Dictionary<Entity, HashSet<Entity>>();
        float nextLineRuleCheck;
        bool lineRulesReady;

        void SetupLineSpeedRules()
        {
            AddBinding(new TriggerBinding<int, int, int>(Group, "setLineSpeedRule", SetLineSpeedRule));
        }

        bool TryGetLineSpeedRule(Entity line, out bool includeRoad) => lineSpeedRules.TryGetValue(line, out includeRoad);

        int CountLineSpeedOverrides(Entity line)
        {
            if (!lineRuleCoverage.TryGetValue(line, out var coverage)) return 0;
            int count = 0;
            foreach (var lane in coverage) if (lineLaneLimits.ContainsKey(lane)) count++;
            return count;
        }

        void SetLineSpeedRule(int id, int version, int mode)
        {
            if (!lineRulesReady || !speedLinesVisible || mode < 0 || mode > 2) return;
            var line = new Entity { Index = id, Version = version };
            if (line == Entity.Null || line != selectedSpeedLine) return;
            if (mode == 0) lineSpeedRules.Remove(line);
            else
            {
                var type = SpeedLineType(line);
                if (type == TrackTypes.None || (mode == 2 && type != TrackTypes.Tram)) return;
                lineSpeedRules[line] = mode == 2;
            }
            ReconcileLineSpeedRules();
            RefreshSpeedLines();
        }

        void ClearLineSpeedRules()
        {
            lineSpeedRules.Clear();
            lineLaneLimits.Clear();
            lineRuleCoverage.Clear();
            nextLineRuleCheck = 0f;
        }

        void TickLineSpeedRules()
        {
            if (!lineRulesReady || (lineSpeedRules.Count == 0 && lineLaneLimits.Count == 0) ||
                UnityEngine.Time.unscaledTime < nextLineRuleCheck) return;
            ReconcileLineSpeedRules();
        }

        void ReconcileLineSpeedRules()
        {
            nextLineRuleCheck = UnityEngine.Time.unscaledTime + 3f;
            var requested = new Dictionary<Entity, float>();
            var expired = new List<Entity>();
            lineRuleCoverage.Clear();
            foreach (var pair in lineSpeedRules)
            {
                if (!Live<TransportLine>(pair.Key)) { expired.Add(pair.Key); continue; }
                var coverage = new HashSet<Entity>();
                if (!TryCollectSpeedLine(pair.Key, coverage, out float target, out bool complete) ||
                    !complete || !(target > 0) || float.IsInfinity(target)) continue;
                if (!pair.Value) coverage.RemoveWhere(IsRoadTrackLane);
                lineRuleCoverage.Add(pair.Key, coverage);
                foreach (var lane in coverage)
                    if (!requested.TryGetValue(lane, out float other) || target > other) requested[lane] = target;
            }
            foreach (var line in expired) lineSpeedRules.Remove(line);

            // Lanes no longer on an opted-in route also need a restoration pass.
            foreach (var lane in lineLaneLimits.Keys)
                if (!requested.ContainsKey(lane)) requested.Add(lane, 0f);
            foreach (var pair in requested)
            {
                if (!Live<TrackLane>(pair.Key)) { lineLaneLimits.Remove(pair.Key); continue; }
                var track = EntityManager.GetComponentData<TrackLane>(pair.Key);
                bool owned = lineLaneLimits.TryGetValue(pair.Key, out var prior);
                float current = track.m_SpeedLimit;
                if (float.IsNaN(current) || float.IsInfinity(current) || current < 0f) { lineLaneLimits.Remove(pair.Key); continue; }
                // A rebuilt lane or a manual speed edit supplies a new baseline.
                float baseline = owned && current == prior.applied ? prior.original : current;
                float desired = Math.Max(baseline, pair.Value);
                if (desired != current)
                {
                    track.m_SpeedLimit = desired;
                    EntityManager.SetComponentData(pair.Key, track);
                    EntityManager.AddComponent<PathfindUpdated>(pair.Key);
                }
                if (desired > baseline)
                    lineLaneLimits[pair.Key] = new LineLaneLimit { original = baseline, applied = desired };
                else lineLaneLimits.Remove(pair.Key);
            }
        }

        void WriteLineSpeedRules<TWriter>(TWriter writer) where TWriter : IWriter
        {
            writer.Write(lineSpeedRules.Count);
            foreach (var pair in lineSpeedRules) { writer.Write(pair.Key); writer.Write(pair.Value); }
            writer.Write(lineLaneLimits.Count);
            foreach (var pair in lineLaneLimits)
            {
                writer.Write(pair.Key);
                writer.Write(pair.Value.original);
                writer.Write(pair.Value.applied);
            }
        }

        void ReadLineSpeedRules<TReader>(TReader reader) where TReader : IReader
        {
            ClearLineSpeedRules();
            reader.Read(out int rules);
            for (int i = 0; i < rules; i++)
            {
                reader.Read(out Entity line);
                reader.Read(out bool road);
                if (line != Entity.Null) lineSpeedRules[line] = road;
            }
            reader.Read(out int lanes);
            for (int i = 0; i < lanes; i++)
            {
                reader.Read(out Entity lane);
                reader.Read(out float original);
                reader.Read(out float applied);
                if (lane != Entity.Null && original >= 0f && applied > original && !float.IsInfinity(applied))
                    lineLaneLimits[lane] = new LineLaneLimit { original = original, applied = applied };
            }
        }
    }
}
