using System.Collections.Generic;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game.Net;
using Game.Prefabs;
using Game.Vehicles;
using Newtonsoft.Json;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using TrackLane = Game.Net.TrackLane;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        sealed class SpeedOverride
        {
            public int id, factor;
            public LaneAddress lane;
            public float baseline, applied;
            public Bezier4x3 shape;
        }

        readonly List<SpeedOverride> speedSettings = new List<SpeedOverride>();
        ValueBinding<string> speedControl, speedOverrides;
        int nextSpeedId, speedVersion = -1, speedIndex = -1;
        LaneAddress speedSelection;
        float speedPreviewBend, nextSpeedCheck;

        void SetupSpeedControl()
        {
            AddBinding(speedControl = new ValueBinding<string>(Group, "speedControl", "{}"));
            AddBinding(speedOverrides = new ValueBinding<string>(Group, "speedOverrides", "[]"));
            AddBinding(new TriggerBinding<int, int, int>(Group, "setSpeedFactor", SetSpeedFactor));
            AddBinding(new TriggerBinding<int, int>(Group, "restoreSpeedOverride", RestoreSpeedOverride));
        }

        void ClearSpeedControlSession()
        {
            ResetCrossovers();
            speedSettings.Clear();
            nextSpeedId = 0;
            nextSpeedCheck = 0;
            speedSelection = null;
            speedVersion = speedIndex = -1;
            speedControl.Update("{}");
            speedOverrides.Update("[]");
        }

        SpeedOverride SpeedSetting(Entity lane)
        {
            if (speedSettings.Count == 0) return null;
            Entity owner = OwnerOf(lane);
            foreach (var setting in speedSettings)
                if (setting.lane.owner == owner && SameLane(lane, setting.lane)) return setting;
            return null;
        }

        const int SpeedFactorStep = 10;

        static bool ValidSpeedFactor(int factor)
        {
            return factor >= 0 && factor <= 100 && factor % SpeedFactorStep == 0;
        }

        void PublishSpeedSettings()
        {
            var entries = new List<object>();
            foreach (var setting in speedSettings)
            {
                var lane = setting.lane;
                string label = L("선로 #", "Track #") + lane.owner.Index + L(" · 주행선 #", " · Lane #") + lane.entity.Index;
                if (setting.factor == 100) label += L(" · 복원 대기", " · Restoration pending");
                entries.Add(new { setting.id, setting.factor, label });
            }
            speedOverrides.Update(JsonConvert.SerializeObject(entries));
        }

        List<TrainData> SpeedModels()
        {
            var models = new List<TrainData>();
            using (var all = vehicles.ToComponentDataArray<TrainData>(Allocator.Temp))
                foreach (var model in all)
                    if (model.m_MaxSpeed > 0f && model.m_Turning.x > 0f && !models.Contains(model)) models.Add(model);
            return models;
        }

        struct SpeedProfile
        {
            public TrainData model;
            public float limit, baseline;

            public float Cap(int factor)
            {
                float bend = baseline * (factor * 0.01f);
                return 3.6f * math.min(model.m_MaxSpeed, VehicleUtils.GetMaxDriveSpeed(model, limit, bend));
            }
        }

        bool TrySpeedEffect(Entity lane, float baseline, List<TrainData> models, out SpeedProfile profile)
        {
            profile = default;
            if (!Live<TrackLane>(lane) || !Live<PrefabRef>(lane) || !math.isfinite(baseline) || baseline <= 0f) return false;
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab;
            if (!Live<TrackLaneData>(prefab)) return false;
            var types = EntityManager.GetComponentData<TrackLaneData>(prefab).m_TrackTypes;
            float limit = EntityManager.GetComponentData<TrackLane>(lane).m_SpeedLimit;
            float maxLoss = 0f;
            foreach (var model in models)
            {
                if ((types & model.m_TrackType) == 0) continue;
                float straight = math.min(model.m_MaxSpeed, VehicleUtils.GetMaxDriveSpeed(model, limit, 0f));
                float curved = math.min(model.m_MaxSpeed, VehicleUtils.GetMaxDriveSpeed(model, limit, baseline));
                if (!math.isfinite(straight) || !math.isfinite(curved) || straight - curved < 0.001f) continue;
                float loss = (straight - curved) / straight;
                if (loss <= maxLoss) continue;
                maxLoss = loss;
                profile = new SpeedProfile { model = model, limit = limit, baseline = baseline };
            }
            return maxLoss > 0f;
        }

        void PreviewSpeedControl(int version, int index, Finding row)
        {
            speedSelection = null;
            speedVersion = version;
            speedIndex = index;
            if (IsScheduledStop(row) || !Live<TrackLane>(row.entity) || IsBuildingTrack(row.entity))
            {
                speedControl.Update("{}");
                return;
            }
            var setting = SpeedSetting(row.entity);
            float current = EntityManager.GetComponentData<TrackLane>(row.entity).m_Curviness;
            float baseline = setting == null ? OriginalCrossoverBend(row.entity, current) : setting.baseline;
            bool available = TrySpeedEffect(row.entity, baseline, SpeedModels(), out var profile);
            string detail = available ? L("선택한 주행선에서 곡선 감속의 영향을 가장 크게 받는 차종의 예상 속도 상한입니다.", "Estimated speed cap on the selected lane for the vehicle most affected by curve slowdown.") :
                L("이 주행선은 곡선 감속을 꺼도 계산상 속도 상한이 올라가지 않습니다.", "Disabling curve slowdown would not raise this lane's estimated speed cap.");
            if (crossoverChanges.ContainsKey(row.entity)) detail += L(" 건넘선 본선 속도를 적용 중입니다. 수동 굴곡 설정을 선택하면 그 설정이 우선합니다.", " Mainline crossover speed is active. A manual curve factor takes precedence.");
            int factor = setting == null ? 100 : setting.factor;
            if (available || setting != null)
            {
                speedSelection = Address(row.entity, new Dictionary<Entity, LaneAddress>());
                speedPreviewBend = current;
                if (row.neighbor != Entity.Null)
                    detail += L(" 연결부를 이루는 두 주행선 중 #", " This applies only to lane #") + row.entity.Index + L("에만 적용됩니다.", " of the two lanes in this connection.");
            }
            var options = new List<object>();
            for (int value = 0; value <= 100; value += SpeedFactorStep)
            {
                bool changed = speedSelection != null && value != factor && (value == 100 || available);
                options.Add(new { factor = value, cap = available ? (float?)profile.Cap(value) : null, changed, enabled = changed });
            }
            speedControl.Update(JsonConvert.SerializeObject(new { version, index, available = speedSelection != null, factor, detail, options }));
        }

        void SetSpeedFactor(int version, int index, int factor)
        {
            if (speedSelection == null || version != generation || version != speedVersion || index != speedIndex ||
                version != offeredVersion || index != offeredIndex || index < 0 || index >= results.Count ||
                requested || settleFrames > 0 || BatchRunning || !ValidSpeedFactor(factor)) return;
            var row = results[index];
            Entity lane = row.entity;
            if (!SameLane(lane, speedSelection) || IsBuildingTrack(lane)) { requested = true; return; }
            var track = EntityManager.GetComponentData<TrackLane>(lane);
            var setting = SpeedSetting(lane);
            if (track.m_Curviness != speedPreviewBend || setting != null && track.m_Curviness != setting.applied)
            {
                requested = true;
                return;
            }
            if (!CanSetLaneSpeed(lane, factor, SpeedModels())) return;
            ClearManualGradeResult();
            SetLaneSpeed(lane, factor);
            repairMessage = string.Format(L("주행선 #{0}에 굴곡 반영률 {1}%를 적용했습니다.", "Applied a curve factor of {1}% to lane #{0}."), lane.Index, factor);
            PublishSpeedSettings();
            requested = true;
        }

        bool CanSetLaneSpeed(Entity lane, int factor, List<TrainData> models)
        {
            if (!Live<TrackLane>(lane) || !Live<Curve>(lane) || !Live<Lane>(lane) || !Live<PrefabRef>(lane) ||
                IsBuildingTrack(lane) || OwnerOf(lane) == Entity.Null) return false;
            var setting = SpeedSetting(lane);
            if (factor == 100) return setting != null;
            if (!ValidSpeedFactor(factor) || setting != null && setting.factor == factor) return false;
            float current = EntityManager.GetComponentData<TrackLane>(lane).m_Curviness;
            if (setting != null && current != setting.applied) return false;
            return TrySpeedEffect(lane, setting == null ? OriginalCrossoverBend(lane, current) : setting.baseline, models, out _);
        }

        void SetLaneSpeed(Entity lane, int factor)
        {
            var setting = SpeedSetting(lane);
            if (factor == 100)
            {
                if (setting != null) RestoreOrQueueSpeed(setting);
                return;
            }
            var track = EntityManager.GetComponentData<TrackLane>(lane);
            bool add = setting == null;
            if (add)
            {
                setting = new SpeedOverride { id = ++nextSpeedId, lane = Address(lane, new Dictionary<Entity, LaneAddress>()), baseline = OriginalCrossoverBend(lane, track.m_Curviness),
                    shape = EntityManager.GetComponentData<Curve>(lane).m_Bezier };
            }
            track.m_Curviness = setting.baseline * (0.01f * factor);
            EntityManager.SetComponentData(lane, track);
            setting.factor = factor;
            setting.applied = track.m_Curviness;
            if (add) speedSettings.Add(setting);
            // Manual settings take ownership as soon as they are applied.
            if (crossoverChanges.Remove(lane)) nextCrossoverCheck = 0;
        }

        // On a changed physical curve, a zero setting can mask the newly computed
        // bend. Update a geometric baseline only when its former value was native.
        float RevisedSpeedBaseline(Entity lane, SpeedOverride setting, Curve curve)
        {
            var prefab = setting.lane.prefab;
            if (!Live<NetLaneData>(prefab) || !Live<TrackLaneData>(prefab)) return setting.baseline;
            float width = EntityManager.GetComponentData<NetLaneData>(prefab).m_Width;
            float cap = Live<NodeLane>(lane) ? EntityManager.GetComponentData<TrackLaneData>(prefab).m_MaxCurviness : float.PositiveInfinity;
            return RevisedBend(setting.baseline, NetUtils.CalculateCurviness(WithShape(setting.shape), width),
                NetUtils.CalculateCurviness(curve, width), cap);
        }

        // A replacement running lane may have a new entity index. Its owner, prefab
        // and serializable path nodes identify the original travel direction.
        bool SyncSpeedSetting(SpeedOverride setting, bool restore, out bool wrote, out bool resolved)
        {
            wrote = false;
            Entity previous = setting.lane.entity;
            Entity lane = ResolveLane(setting.lane);
            resolved = lane != Entity.Null;
            if (lane == Entity.Null) return IsCurrent(setting.lane.owner);
            if (IsBuildingTrack(lane)) return false;
            var track = EntityManager.GetComponentData<TrackLane>(lane);
            float value = track.m_Curviness;
            if (!math.isfinite(value) || value < 0f) return false;
            var curve = EntityManager.GetComponentData<Curve>(lane);
            bool changedShape = !Same(curve.m_Bezier, setting.shape);
            if (value == setting.applied)
            {
                if (changedShape) setting.baseline = RevisedSpeedBaseline(lane, setting, curve);
            }
            else if (value != setting.baseline)
            {
                // With no rebuild or shape change this is another writer's new
                // value. Relinquish the setting without overwriting their change.
                if (lane == previous && !changedShape) return false;
                setting.baseline = value;
            }
            setting.shape = curve.m_Bezier;
            setting.applied = setting.baseline * (0.01f * setting.factor);
            float target = restore ? setting.baseline : setting.applied;
            if (value != target)
            {
                track.m_Curviness = target;
                EntityManager.SetComponentData(lane, track);
                wrote = true;
            }
            return true;
        }

        bool RestoreOrQueueSpeed(SpeedOverride setting)
        {
            bool keep = SyncSpeedSetting(setting, true, out _, out bool resolved);
            if (resolved || !keep)
            {
                speedSettings.Remove(setting);
                return true;
            }
            // Preserve the last applied value and its original while the game's lane
            // generator is between the old and replacement lane. This state is saved.
            setting.factor = 100;
            return false;
        }

        void RestoreSpeedOverride(int version, int id)
        {
            if (version != generation || BatchRunning || settleFrames > 0) return;
            var setting = speedSettings.Find(s => s.id == id);
            if (setting == null) return;
            ClearManualGradeResult();
            bool restored = RestoreOrQueueSpeed(setting);
            PublishSpeedSettings();
            repairMessage = restored ? L("선택한 주행선의 곡선 감속 설정을 해제했습니다.", "Removed the curve factor override for the selected lane.") :
                L("선택한 주행선이 다시 생성되면 기본 곡선 감속을 복원합니다.", "The original curve slowdown will return when the lane is rebuilt.");
            requested = true;
        }

        void TickSpeedControls()
        {
            if (speedSettings.Count == 0 || settleFrames > 0 || BatchRunning || UnityEngine.Time.unscaledTime < nextSpeedCheck) return;
            nextSpeedCheck = UnityEngine.Time.unscaledTime + 1f;
            bool changed = false, remeasure = false;
            for (int i = speedSettings.Count - 1; i >= 0; i--)
            {
                var setting = speedSettings[i];
                Entity previous = setting.lane.entity;
                bool pendingRestore = setting.factor == 100;
                bool keep = SyncSpeedSetting(setting, pendingRestore, out bool wrote, out bool resolved);
                if (!keep || pendingRestore && resolved)
                {
                    speedSettings.RemoveAt(i);
                    changed = true;
                }
                else changed |= previous != setting.lane.entity;
                remeasure |= wrote;
            }
            if (changed) PublishSpeedSettings();
            if (changed || remeasure) requested = true;
        }

        void WriteSpeedOverrides<TWriter>(TWriter writer) where TWriter : IWriter
        {
            writer.Write(speedSettings.Count);
            foreach (var setting in speedSettings)
            {
                writer.Write(setting.id);
                writer.Write(setting.factor);
                writer.Write(setting.lane.entity);
                writer.Write(setting.lane.owner);
                writer.Write(setting.lane.prefab);
                writer.Write(setting.lane.topology);
                writer.Write(setting.baseline);
                writer.Write(setting.applied);
                writer.Write(setting.shape);
            }
        }

        void ReadSpeedOverrides<TReader>(TReader reader) where TReader : IReader
        {
            speedSettings.Clear();
            nextSpeedId = 0;
            int count;
            reader.Read(out count);
            for (int i = 0; i < count; i++)
            {
                var setting = new SpeedOverride { lane = new LaneAddress() };
                reader.Read(out setting.id);
                reader.Read(out setting.factor);
                reader.Read(out setting.lane.entity);
                reader.Read(out setting.lane.owner);
                reader.Read(out setting.lane.prefab);
                reader.Read(out setting.lane.topology);
                reader.Read(out setting.baseline);
                reader.Read(out setting.applied);
                reader.Read(out setting.shape);
                if (setting.id <= 0 || !ValidSpeedFactor(setting.factor) ||
                    !math.isfinite(setting.baseline) || setting.baseline < 0f || !math.isfinite(setting.applied)) continue;
                speedSettings.Add(setting);
                nextSpeedId = math.max(nextSpeedId, setting.id);
            }
            PublishSpeedSettings();
        }
    }
}
