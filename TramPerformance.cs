using System;
using System.Collections.Generic;
using System.IO;
using Colossal.UI.Binding;
using Game;
using Game.Net;
using Game.Prefabs;
using Newtonsoft.Json;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        sealed class PerformanceSettings
        {
            float speedKmh;
            // Unity Mono uses extended precision for division. Store the rounded ECS float once
            // so ownership checks compare against the same bits that we actually wrote.
            [JsonIgnore] public float EcsSpeed { get; private set; }
            [JsonProperty(Required = Required.Always)]
            public float speed
            {
                get => speedKmh;
                set { speedKmh = value; EcsSpeed = value / 3.6f; }
            }
            [JsonProperty(Required = Required.Always)] public float acceleration;
            public float braking; // Missing from early tram settings. Zero leaves each model's braking alone.

            public bool IsValid() => speed >= 1f && speed <= 1000f && acceleration >= 0.1f && acceleration <= 100f &&
                (braking == 0f || braking >= 0.1f && braking <= 100f);

            public VehiclePerformance ApplyTo(VehiclePerformance baseline) =>
                new VehiclePerformance(EcsSpeed, acceleration, braking > 0f ? braking : baseline.braking);

            public bool Matches(VehiclePerformance current) => SamePerformanceValue(EcsSpeed, current.speed) &&
                SamePerformanceValue(acceleration, current.acceleration) && (braking == 0f || SamePerformanceValue(braking, current.braking));
        }

        struct VehiclePerformance
        {
            public readonly float speed, acceleration, braking;
            public VehiclePerformance(float speed, float acceleration, float braking)
            {
                this.speed = speed;
                this.acceleration = acceleration;
                this.braking = braking;
            }
        }

        sealed class PerformanceModel
        {
            public readonly string name;
            private readonly string labelKo, labelEn;
            public string label => L(labelKo, labelEn);
            public Entity entity;
            public VehiclePerformance original;
            public PerformanceSettings applied;

            public PerformanceModel(string name, string labelKo, string labelEn)
            {
                this.name = name;
                this.labelKo = labelKo;
                this.labelEn = labelEn;
            }

            // Only restore fields whose current value still matches our last write.
            public VehiclePerformance BeforeOverride(VehiclePerformance current)
            {
                if (applied == null) return current;
                return new VehiclePerformance(current.speed == applied.EcsSpeed ? original.speed : current.speed,
                    current.acceleration == applied.acceleration ? original.acceleration : current.acceleration,
                    applied.braking > 0f && current.braking == applied.braking ? original.braking : current.braking);
            }
        }

        sealed class PerformanceGroup
        {
            public readonly string key;
            private readonly string labelKo, labelEn;
            public string label => L(labelKo, labelEn);
            public readonly TrackTypes type;
            public readonly PerformanceModel[] models; // Adjacent entries are the engine and car of one consist.
            public ValueBinding<string> binding;
            public PerformanceSettings settings;
            public string path, lastReport;
            public (string ko, string en) message;
            public string localizedMessage => L(message.ko, message.en);
            public bool pending;

            public PerformanceGroup(string key, string labelKo, string labelEn, TrackTypes type, params PerformanceModel[] models)
            {
                this.key = key;
                this.labelKo = labelKo;
                this.labelEn = labelEn;
                this.type = type;
                this.models = models;
            }
        }

        readonly PerformanceGroup[] performanceGroups = {
            new PerformanceGroup("tram", "기본 트램", "Base-game trams", TrackTypes.Tram,
                new PerformanceModel("TramEngine01", "본체", "Engine"), new PerformanceModel("TramCar01", "객차", "Car")),
            new PerformanceGroup("train", "기본 여객열차", "Base-game passenger trains", TrackTypes.Train,
                new PerformanceModel("EU_TrainPassengerEngine01", "유럽형 본체", "European engine"), new PerformanceModel("EU_TrainPassengerCar01", "유럽형 객차", "European car"),
                new PerformanceModel("NA_TrainPassengerEngine01", "북미형 본체", "North American engine"), new PerformanceModel("NA_TrainPassengerCar01", "북미형 객차", "North American car"))
        };
        bool performanceCityLoaded;
        float nextPerformanceCheck;

        void SetupTramPerformance()
        {
            foreach (var group in performanceGroups)
            {
                group.path = Path.Combine(Application.persistentDataPath, "ModsSettings", "RailInspector", group.key + "-performance.json");
                string suffix = group.key == "tram" ? "TramPerformance" : "TrainPerformance";
                AddBinding(group.binding = new ValueBinding<string>(Group, group.key + "Performance", "{}"));
                AddBinding(new TriggerBinding<float, float, float>(Group, "set" + suffix,
                    (speed, acceleration, braking) => SetVehiclePerformance(group, speed, acceleration, braking)));
                AddBinding(new TriggerBinding(Group, "reset" + suffix, () => ResetVehiclePerformance(group)));
            }
        }

        void LoadTramPerformance(GameMode mode)
        {
            performanceCityLoaded = mode == GameMode.Game;
            if (!performanceCityLoaded) return;
            nextPerformanceCheck = 0f;
            foreach (var group in performanceGroups)
            {
                group.settings = null;
                group.message = default;
                try
                {
                    if (File.Exists(group.path))
                    {
                        var saved = JsonConvert.DeserializeObject<PerformanceSettings>(File.ReadAllText(group.path));
                        if (saved == null || !saved.IsValid()) throw new InvalidDataException("Invalid vehicle performance settings");
                        group.settings = saved;
                    }
                }
                catch (Exception error) { PerformanceError(group, ("저장된 설정을 읽을 수 없습니다.", "Unable to read saved vehicle settings."), error); }
                group.pending = group.settings != null;
            }
        }

        void LeaveTramPerformance()
        {
            performanceCityLoaded = false;
            foreach (var group in performanceGroups)
            {
                foreach (var model in group.models) ReleasePerformanceModel(group, model);
                group.pending = false;
                group.settings = null;
                group.message = default;
                group.lastReport = null;
                group.binding?.Update("{}");
            }
        }

        void ReleasePerformanceModel(PerformanceGroup group, PerformanceModel model)
        {
            try
            {
                if (model.applied != null && World != null && World.IsCreated && Live<TrainData>(model.entity))
                    WritePerformance(model.entity, model.BeforeOverride(ReadPerformance(model.entity)));
            }
            catch (Exception error) { PerformanceError(group, ("이전 차량 값을 복원할 수 없습니다.", "Unable to restore the previous vehicle values."), error); }
            model.entity = Entity.Null;
            model.applied = null;
        }

        bool FindPerformanceModels(PerformanceGroup group)
        {
            if (Array.TrueForAll(group.models, model => Live<TrainData>(model.entity))) return true;
            var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
            var found = new Entity[group.models.Length];
            var duplicate = new bool[found.Length];
            if (prefabs != null)
            {
                using (var entities = vehicles.ToEntityArray(Allocator.Temp))
                {
                    foreach (var entity in entities)
                    {
                        if (!Live<TrainData>(entity) || EntityManager.GetComponentData<TrainData>(entity).m_TrackType != group.type ||
                            !prefabs.TryGetPrefab(entity, out TrainPrefab prefab)) continue;
                        for (int i = 0; i < found.Length; ++i)
                        {
                            if (group.models[i].name != prefab.name) continue;
                            duplicate[i] = found[i] != Entity.Null;
                            found[i] = entity;
                            break;
                        }
                    }
                }
            }

            bool available = false;
            for (int i = 0; i < found.Length; i += 2)
            {
                if (found[i] == Entity.Null || found[i + 1] == Entity.Null || duplicate[i] || duplicate[i + 1])
                    found[i] = found[i + 1] = Entity.Null;
                else available = true;
            }
            for (int i = 0; i < found.Length; ++i)
            {
                var model = group.models[i];
                if (model.entity == found[i]) continue;
                ReleasePerformanceModel(group, model);
                model.entity = found[i];
                if (model.entity != Entity.Null && group.settings != null) group.pending = true;
            }
            return available;
        }

        VehiclePerformance ReadPerformance(Entity entity)
        {
            var data = EntityManager.GetComponentData<TrainData>(entity);
            return new VehiclePerformance(data.m_MaxSpeed, data.m_Acceleration, data.m_Braking);
        }

        void WritePerformance(Entity entity, VehiclePerformance values)
        {
            var data = EntityManager.GetComponentData<TrainData>(entity);
            if (data.m_MaxSpeed == values.speed && data.m_Acceleration == values.acceleration && data.m_Braking == values.braking) return;
            data.m_MaxSpeed = values.speed;
            data.m_Acceleration = values.acceleration;
            data.m_Braking = values.braking;
            EntityManager.SetComponentData(entity, data);
        }

        void TickTramPerformance()
        {
            if (!performanceCityLoaded || UnityEngine.Time.unscaledTime < nextPerformanceCheck) return;
            nextPerformanceCheck = UnityEngine.Time.unscaledTime + 2f;
            foreach (var group in performanceGroups) RefreshVehiclePerformance(group);
        }

        void RefreshVehiclePerformance(PerformanceGroup group)
        {
            try
            {
                bool available = FindPerformanceModels(group);
                if (available && group.pending)
                {
                    group.pending = false;
                    ChangeVehiclePerformance(group, group.settings, false);
                }
                PublishVehiclePerformance(group, available);
            }
            catch (Exception error)
            {
                PerformanceError(group, ("차량 설정을 확인할 수 없습니다.", "Unable to read vehicle settings."), error);
                PublishVehiclePerformance(group, false);
            }
        }

        void SetVehiclePerformance(PerformanceGroup group, float speed, float acceleration, float braking)
        {
            if (!performanceCityLoaded) return;
            var settings = new PerformanceSettings { speed = speed, acceleration = acceleration, braking = braking };
            if (!settings.IsValid())
                group.message = ("최고속도는 1~1000 km/h, 가속도와 선택한 제동력은 0.1~100 사이로 입력하세요.", "Enter a top speed from 1 to 1000 km/h and acceleration and optional braking from 0.1 to 100.");
            else
            {
                try
                {
                    if (FindPerformanceModels(group)) ChangeVehiclePerformance(group, settings, true);
                    else group.message = ("본체와 객차를 찾을 수 없습니다.", "The engines and cars could not be found.");
                }
                catch (Exception error) { PerformanceError(group, ("차량 설정을 적용하거나 저장할 수 없습니다.", "Unable to apply or save vehicle settings."), error); }
            }
            RefreshVehiclePerformance(group);
        }

        void ResetVehiclePerformance(PerformanceGroup group)
        {
            if (!performanceCityLoaded) return;
            try
            {
                FindPerformanceModels(group);
                ChangeVehiclePerformance(group, null, true);
                group.message = ("사용자 설정을 해제했습니다.", "Restored default vehicle settings.");
            }
            catch (Exception error) { PerformanceError(group, ("차량 설정을 해제할 수 없습니다.", "Unable to restore default vehicle settings."), error); }
            RefreshVehiclePerformance(group);
        }

        void ChangeVehiclePerformance(PerformanceGroup group, PerformanceSettings settings, bool save)
        {
            // On automatic load, apply only to newly found models. Existing values may now belong to another mod.
            var models = Array.FindAll(group.models, model => model.entity != Entity.Null && (save || model.applied == null));
            var before = new VehiclePerformance[models.Length];
            var original = new VehiclePerformance[models.Length];
            for (int i = 0; i < models.Length; ++i)
            {
                before[i] = ReadPerformance(models[i].entity);
                original[i] = models[i].BeforeOverride(before[i]);
            }
            int written = 0;
            try
            {
                while (written < models.Length)
                {
                    WritePerformance(models[written].entity, settings?.ApplyTo(original[written]) ?? original[written]);
                    ++written;
                }
                if (save) SaveVehicleSettings(group.path, settings);
            }
            catch
            {
                for (int i = 0; i < written; ++i) WritePerformance(models[i].entity, before[i]);
                throw;
            }
            for (int i = 0; i < models.Length; ++i)
            {
                models[i].original = original[i];
                models[i].applied = settings;
            }
            group.settings = settings;
            group.pending = false;
            group.message = default;
        }

        static void SaveVehicleSettings(string path, PerformanceSettings settings)
        {
            if (settings == null)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonConvert.SerializeObject(settings, Formatting.Indented));
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        static bool SamePerformanceValue(float first, float second)
        {
            if (first == second) return true;
            float scale = Math.Max(Math.Abs(first), Math.Abs(second));
            return !float.IsInfinity(scale) && Math.Abs(first - second) <= scale * 2e-7f;
        }

        static float DisplaySpeed(PerformanceSettings settings, float speed) =>
            settings != null && SamePerformanceValue(speed, settings.EcsSpeed) ? settings.speed : (float)Math.Round(speed * 3.6d, 4);

        static string DescribePerformanceMismatch(PerformanceSettings saved, string label, VehiclePerformance current)
        {
            var changes = new List<string>();
            if (!SamePerformanceValue(saved.EcsSpeed, current.speed))
                changes.Add(string.Format(L("최고속도 {0:G7} → {1:G7} km/h", "Top speed {0:G7} → {1:G7} km/h"), saved.speed, current.speed * 3.6d));
            if (!SamePerformanceValue(saved.acceleration, current.acceleration))
                changes.Add(string.Format(L("가속도 {0:G7} → {1:G7} m/s²", "Acceleration {0:G7} → {1:G7} m/s²"), saved.acceleration, current.acceleration));
            if (saved.braking > 0f && !SamePerformanceValue(saved.braking, current.braking))
                changes.Add(string.Format(L("제동력 {0:G7} → {1:G7} m/s²", "Braking {0:G7} → {1:G7} m/s²"), saved.braking, current.braking));
            return label + L(" 저장값 → 현재값 · ", " saved → current · ") + string.Join(", ", changes);
        }

        void PublishVehiclePerformance(PerformanceGroup group, bool available)
        {
            VehiclePerformance first = default;
            string firstLabel = null;
            var rows = new List<object>();
            var differences = new List<string>();
            bool needsSync = false;
            bool customBraking = group.settings != null && group.settings.braking > 0f;
            string status = group.localizedMessage;
            string mismatch = null;
            if (available)
            {
                foreach (var model in group.models)
                {
                    if (model.entity == Entity.Null) continue;
                    var current = ReadPerformance(model.entity);
                    float kmh = DisplaySpeed(group.settings, current.speed);
                    rows.Add(new { prefab = model.name, model.label, speed = kmh, current.acceleration, current.braking });
                    if (firstLabel == null) { first = current; firstLabel = model.label; }
                    bool differentMotion = !SamePerformanceValue(current.speed, first.speed) || !SamePerformanceValue(current.acceleration, first.acceleration);
                    bool differentBraking = !SamePerformanceValue(current.braking, first.braking);
                    if (differentMotion || differentBraking)
                        differences.Add(string.Format(L("{0} {1:0.##} km/h · 가속도 {2:0.##} · 제동력 {3:0.##}", "{0} {1:0.##} km/h · acceleration {2:0.##} · braking {3:0.##}"), model.label, kmh, current.acceleration, current.braking));
                    if (mismatch == null && group.settings != null && !group.settings.Matches(current))
                        mismatch = DescribePerformanceMismatch(group.settings, model.label, current);
                    needsSync |= differentMotion || (customBraking && differentBraking) || mismatch != null;
                }
                if (differences.Count > 0)
                    status = (status + " " + firstLabel + L(" 기준 표시. ", " shown. ") + string.Join(" / ", differences)).Trim();
                if (mismatch != null) status = (status + " " + mismatch).Trim();
            }
            else if (string.IsNullOrEmpty(status)) status = group.label + L(" 본체와 객차를 찾는 중입니다.", " engines and cars are loading.");
            string json = JsonConvert.SerializeObject(new { available, speed = available ? (float?)DisplaySpeed(group.settings, first.speed) : null,
                acceleration = available ? (float?)first.acceleration : null, braking = available ? (float?)first.braking : null,
                custom = group.settings != null, customBraking, needsSync, status = status ?? "", models = rows,
                savedSpeed = group.settings?.speed, savedAcceleration = group.settings?.acceleration, savedBraking = group.settings?.braking });
            if (json == group.lastReport) return;
            group.lastReport = json;
            group.binding.Update(json);
        }

        static void PerformanceError(PerformanceGroup group, (string ko, string en) message, Exception error)
        {
            group.message = message;
            Debug.LogException(error);
        }
    }
}
