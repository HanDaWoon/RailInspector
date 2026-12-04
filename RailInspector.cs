using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game;
using Game.Common;
using Game.Modding;
using Game.Net;
using Game.Pathfind;
using Game.Prefabs;
using Game.Rendering;
using Game.SceneFlow;
using Game.Tools;
using Game.UI;
using Game.Vehicles;
using Newtonsoft.Json;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using TrackLane = Game.Net.TrackLane;

[assembly: System.Reflection.AssemblyTitle("Rail Operations")]
[assembly: System.Reflection.AssemblyProduct("Rail Operations")]
[assembly: System.Reflection.AssemblyVersion("1.7.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.9.3.0")]

namespace RailInspector
{
    public sealed class Mod : IMod
    {
        public void OnLoad(UpdateSystem updates)
        {
            updates.UpdateAt<InspectionSystem>(SystemUpdatePhase.UIUpdate);
            updates.UpdateBefore<MapMarkerSystem, OverlayRenderSystem>(SystemUpdatePhase.Rendering);
        }

        public void OnDispose() { }
    }

    public sealed partial class InspectionSystem : UISystemBase, IDefaultSerializable
    {
        const string Group = "RailInspector";
        const float StepMeters = 0.25f, BreakPercent = 5f;
        EntityQuery lanes, vehicles;
        ValueBinding<string> report;
        ValueBinding<bool> koreanBinding;
        readonly List<Finding> results = new List<Finding>();
        readonly HashSet<Entity> visitedOwners = new HashSet<Entity>();
        int generation;
        bool requested;
        static bool korean;
        public override GameMode gameMode { get { return GameMode.Game; } }

        static bool UsesKorean(string locale) => string.Equals(locale, "ko", StringComparison.OrdinalIgnoreCase) ||
            (locale != null && (locale.StartsWith("ko-", StringComparison.OrdinalIgnoreCase) ||
                locale.StartsWith("ko_", StringComparison.OrdinalIgnoreCase)));

        static string L(string ko, string en) => korean ? ko : en;

        bool UpdateLocale()
        {
            bool next = UsesKorean(GameManager.instance?.localizationManager?.activeLocaleId);
            if (next == korean) return false;
            korean = next;
            nextPerformanceCheck = 0f;
            koreanBinding.Update(korean);
            return true;
        }

        sealed class Finding
        {
            public string kind, rail, measure, diagnosis;
            public bool junction, review;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public int? pairPrimary, pairOther;
            [JsonIgnore] public PathNode? joint;
            [JsonIgnore] public TrackTypes types;
            [JsonIgnore] public float score;
            [JsonIgnore] public float3 position;
            [JsonIgnore] public float3? pairPosition;
            [JsonIgnore] public float3 DisplayPosition => pairPosition ?? position;
            [JsonIgnore] public Entity entity, neighbor;
        }

        struct End
        {
            public Entity entity;
            public float3 point, inward;
            public TrackTypes types;
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            lanes = GetEntityQuery(new EntityQueryDesc {
                All = new[] { ComponentType.ReadOnly<TrackLane>(), ComponentType.ReadOnly<Curve>(),
                    ComponentType.ReadOnly<Lane>(), ComponentType.ReadOnly<PrefabRef>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() }
            });
            vehicles = GetEntityQuery(ComponentType.ReadOnly<TrainData>(), ComponentType.ReadOnly<PrefabData>());
            AddBinding(koreanBinding = new ValueBinding<bool>(Group, "korean", korean));
            UpdateLocale();
            AddBinding(report = new ValueBinding<string>(Group, "report", "{}"));
            AddBinding(new TriggerBinding(Group, "scan", delegate { requested = true; }));
            AddBinding(new TriggerBinding<int, int>(Group, "locate", Locate));
            SetupRepair();
            SetupCrossovers();
            SetupMarkers();
            SetupNodeLabels();
            SetupStationStops();
            SetupTramPerformance();
            SetupLineTrackSpeeds();
            SetupLineSpeedRules();
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            LeaveTramPerformance();
            ClearLineTrackSpeeds();
            lineRulesReady = false;
            ClearLineSpeedRules();
            base.OnGamePreload(purpose, mode);
            requested = false;
            results.Clear();
            ClearRepairSession();
            ResetMarkers();
            ClearNodeLabels();
            generation++;
            report.Update("{}");
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            LoadTramPerformance(mode);
            lineRulesReady = mode == GameMode.Game;
        }

        protected override void OnDestroy()
        {
            LeaveTramPerformance();
            base.OnDestroy();
        }

        protected override void OnUpdate()
        {
            base.OnUpdate();
            if (UpdateLocale() && results.Count > 0) requested = true;
            TickTramPerformance();
            TickLineSpeedRules();
            TickLineTrackSpeeds();
            UpdateRepairs();
            UpdateManualGradeResult();
            TickSpeedControls();
            TickCrossovers();
            UpdateNodeLabels();
            UpdateHitTargets();
            UpdateManualGradeTargets();
            if (BatchRunning || settleFrames > 0 || !requested) return;
            requested = false;
            ClearManualGrade();
            results.Clear();
            generation++;
            preview.Update("{}");
            try { Scan(); }
            catch (Exception error)
            {
                results.Clear();
                UnityEngine.Debug.LogException(error);
                report.Update(JsonConvert.SerializeObject(new { error = L("검사에 실패했습니다. 게임 로그에서 RailInspector 오류를 확인하세요.", "Track scan failed. Check the game log for the RailInspector error."), generation }));
            }
        }

        void Scan()
        {
            var ends = new Dictionary<PathNode, List<End>>();
            var trackTypes = new Dictionary<Entity, TrackTypes>();
            var models = SpeedModels();
            int count = 0;
            using (var entities = lanes.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity e in entities)
                {
                    var prefab = EntityManager.GetComponentData<PrefabRef>(e).m_Prefab;
                    if (!trackTypes.TryGetValue(prefab, out var types))
                    {
                        types = EntityManager.HasComponent<TrackLaneData>(prefab)
                            ? EntityManager.GetComponentData<TrackLaneData>(prefab).m_TrackTypes & (TrackTypes.Train | TrackTypes.Tram)
                            : TrackTypes.None;
                        trackTypes.Add(prefab, types);
                    }
                    if (types == TrackTypes.None || IsBuildingTrack(e)) continue;
                    count++;
                    Curve curve = EntityManager.GetComponentData<Curve>(e);
                    Lane lane = EntityManager.GetComponentData<Lane>(e);
                    Profile profile = Geometry.Measure(curve.m_Bezier, curve.m_Length);
                    var track = EntityManager.GetComponentData<TrackLane>(e);
                    InspectCurve(e, types, curve.m_Bezier, profile, track, models);
                    float gradeLimit = (types & TrackTypes.Train) != 0 ? 5f : 8f;
                    if (profile.Grade.Value >= gradeLimit)
                        Add(e, types, "급경사", Format(profile.Grade.Value) + "%", profile.Grade.Value / gradeLimit, profile.Grade.Position, review: true);
                    Join(ends, lane.m_StartNode, new End {entity=e, types=types, point=curve.m_Bezier.a, inward=profile.StartDirection});
                    Join(ends, lane.m_EndNode, new End {entity=e, types=types, point=curve.m_Bezier.d, inward=profile.EndDirection});
                }
            }
            ClassifyJunctions(ends);
            AddScheduledStops();
            results.Sort((a, b) => b.score.CompareTo(a.score));
            PairTrackFindings();
            report.Update(JsonConvert.SerializeObject(new { generation, count, items = results, message = repairMessage }));
        }

        void InspectCurve(Entity e, TrackTypes types, Bezier4x3 curve, Profile profile, TrackLane track, List<TrainData> models)
        {
            float loss = 0f, from = 0f, to = 0f;
            TrainData limitingModel = default(TrainData);
            var straight = track;
            straight.m_Curviness = 0f;
            foreach (var model in models)
            {
                if ((types & model.m_TrackType) == 0) continue;
                float baseline = math.min(model.m_MaxSpeed, VehicleUtils.GetMaxDriveSpeed(model, straight));
                float actual = math.min(model.m_MaxSpeed, VehicleUtils.GetMaxDriveSpeed(model, track));
                if (baseline <= 0) continue;
                float fraction = 1f - actual / baseline;
                if (fraction > loss) { loss = fraction; from = baseline; to = actual; limitingModel = model; }
            }
            float radiusLimit = (types & TrackTypes.Train) != 0 ? 80f : 22f;
            float tightness = profile.Curvature.Value * radiusLimit;
            bool sharp = tightness >= 1f && !IsStraightPlan(curve);
            bool gradeBreak = profile.GradeChange.Value >= BreakPercent;
            string kind = null;
            if (loss >= 0.10f)
            {
                Entity prefab = EntityManager.GetComponentData<PrefabRef>(e).m_Prefab;
                kind = "주행선 감속값";
                string diagnosis = L("주행선의 저장된 굴곡값으로 계산한 속도 상한입니다. 선형 비교에 필요한 주행선 폭 정보가 없습니다.", "This speed cap uses the lane's stored curvature. Lane width is unavailable for a geometry comparison.");
                if (EntityManager.HasComponent<NetLaneData>(prefab))
                {
                    float width = EntityManager.GetComponentData<NetLaneData>(prefab).m_Width;
                    float cap = EntityManager.HasComponent<NodeLane>(e) ? EntityManager.GetComponentData<TrackLaneData>(prefab).m_MaxCurviness : float.PositiveInfinity;
                    kind = SpeedCause(curve, limitingModel, track.m_SpeedLimit, width, cap, from, to, out var shapeSpeed, out var flatSpeed);
                    diagnosis = string.Format(L("현재 3차원 형상 {0:0} km/h · 높이를 평탄화한 형상 {1:0} km/h (같은 차종·제한속도 기준). ", "Current 3D geometry {0:0} km/h · Flat geometry {1:0} km/h (same vehicle and track limit). "), shapeSpeed * 3.6f, flatSpeed * 3.6f);
                    if (kind == "수직 굴곡 감속")
                    {
                        diagnosis += L("인접 표본 경사 차 ", "Grade change between adjacent samples: ") + Format(profile.GradeChange.Value) + L("%p (검토 기준 ", " percentage points (review threshold ") + Format(BreakPercent) + L("%p 이상).", " percentage points or more).");
                        if (gradeBreak) diagnosis += L(" 교량 진입부라면 접근 선로의 앞뒤 노드에 높이차를 나누세요.", " At a bridge approach, spread the elevation change across adjoining track nodes.");
                    }
                    else if (kind == "주행선 감속값")
                        diagnosis += L("먼저 이 지점을 지나는 차량의 속도를 확인하세요. 실제로 감속하면 해당 선로 한 구간을 같은 높이로 다시 연결한 뒤 재검사해 값을 비교하세요.", "Check the speed of vehicles passing this point. If they slow down, reconnect this section at the same elevation and rescan to compare.");
                    else if (profile.Curvature.Value > 0f)
                        diagnosis += L("최소 평면 반경 약 ", "Minimum horizontal radius about ") + Format(1f / profile.Curvature.Value) + L(" m (급커브 기준 ", " m (sharp curve at ") + Format(radiusLimit) + L(" m 이하).", " m or less).");
                }
                float3 pos = kind == "곡선 감속" && profile.Curvature.Value > 0f ? profile.Curvature.Position : MathUtils.Position(curve, 0.5f);
                if (kind == "수직 굴곡 감속" && profile.GradeChange.Value > 0f) pos = profile.GradeChange.Position;
                bool review = (kind == "곡선 감속" && sharp) || (kind == "수직 굴곡 감속" && gradeBreak);
                var finding = Add(e, types, kind, string.Format("{0:0} → {1:0} km/h (−{2:0}%)", from * 3.6f, to * 3.6f, loss * 100),
                    loss / 0.1f, pos, review: review);
                finding.diagnosis = diagnosis;
            }
            // A speed limit inherited from another lane may be unrelated to a real
            // defect in this curve. Report its geometry even when the speed cause differs.
            if (sharp && kind != "곡선 감속")
                Add(e, types, "급커브", L("반경 약 ", "Radius about ") + Format(1f / profile.Curvature.Value) + " m", tightness, profile.Curvature.Position, review: true);
            if (gradeBreak && kind != "수직 굴곡 감속")
                Add(e, types, "경사 급변", Format(profile.GradeChange.Value) + "%p", profile.GradeChange.Value / BreakPercent, profile.GradeChange.Position, review: true);
        }

        void Join(Dictionary<PathNode, List<End>> ends, PathNode key, End end)
        {
            List<End> others;
            if (!ends.TryGetValue(key, out others)) ends.Add(key, others = new List<End>());
            foreach (var other in others)
            {
                var types = end.types & other.types;
                if (other.entity == end.entity || types == TrackTypes.None || !Geometry.ThroughJoint(end.inward, other.inward)) continue;
                float3 position = (end.point + other.point) * 0.5f;
                float height = math.abs(end.point.y - other.point.y);
                float slope = math.abs(Geometry.Grade(end.inward) + Geometry.Grade(other.inward));
                if (height >= StepMeters)
                    Add(end.entity, types, "높이 단차", height.ToString("0.00") + " m", height / StepMeters, position, other.entity, key, review: true);
                if (slope >= BreakPercent)
                    Add(end.entity, types, "경사 급변", Format(slope) + "%p", slope / BreakPercent, position, other.entity, key, review: true);
                float turn = math.degrees(Geometry.Angle(-end.inward.xz, other.inward.xz));
                if (turn >= 25f)
                    Add(end.entity, types, "급커브", L("접속각 ", "Connection angle ") + Format(turn) + "°", turn / 25f, position, other.entity, key, review: true);
            }
            others.Add(end);
        }

        static string Format(float value) { return value.ToString("0.#"); }

        Finding Add(Entity entity, TrackTypes types, string kind, string measure, float score, float3 pos, Entity neighbor = default(Entity), PathNode? joint = null, bool review = false)
        {
            var finding = new Finding { entity=entity, neighbor=neighbor, rail=types == TrackTypes.Tram ? "트램" : types == TrackTypes.Train ? "기차" : "공용",
                kind=kind, measure=measure, score=score, position=pos, joint=joint, types=types, review=review };
            results.Add(finding);
            return finding;
        }

        void Locate(int version, int index)
        {
            if (version != generation || index < 0 || index >= results.Count) return;
            Finding row = results[index];
            if (!IsCurrent(row.entity) || (row.neighbor != Entity.Null && !IsCurrent(row.neighbor))) { requested = true; return; }
            if (!IsScheduledStop(row) && (IsBuildingTrack(row.entity) || IsBuildingTrack(row.neighbor))) { requested = true; return; }
            Preview(version, index, row);
            var cameras = World.GetOrCreateSystemManaged<CameraUpdateSystem>();
            var camera = cameras.gamePlayController;
            if (camera == null) return;
            cameras.activeCameraController = camera;
            camera.pivot = row.DisplayPosition;
            camera.zoom = 65f;
        }

        bool IsCurrent(Entity entity)
        {
            return EntityManager.Exists(entity) && !EntityManager.HasComponent<Deleted>(entity);
        }

        // A facility may own the lane directly or through a network or upgrade.
        // A roadside stop being attached to a public edge does not make it the owner.
        bool IsBuildingOwned(Entity entity)
        {
            visitedOwners.Clear();
            while (entity != Entity.Null && EntityManager.Exists(entity) && visitedOwners.Add(entity))
            {
                if (EntityManager.HasComponent<Game.Buildings.Building>(entity) ||
                    EntityManager.HasComponent<Game.Buildings.Extension>(entity)) return true;
                if (!EntityManager.HasComponent<Owner>(entity)) break;
                entity = EntityManager.GetComponentData<Owner>(entity).m_Owner;
            }
            return false;
        }

        bool IsBuildingTrack(Entity lane)
        {
            if (IsBuildingOwned(lane)) return true;
            if (!Live<NodeLane>(lane) || !Live<Lane>(lane)) return false;

            // A public junction can host a turn between two facility tracks.
            // Resolve only this turn's endpoint owners, not every track at the junction.
            Entity node = OwnerOf(lane);
            if (!Live<Node>(node) || !EntityManager.HasBuffer<ConnectedEdge>(node)) return false;
            var path = EntityManager.GetComponentData<Lane>(lane);
            int start = path.m_StartNode.GetOwnerIndex(), end = path.m_EndNode.GetOwnerIndex();
            bool startInside = false, endInside = false;
            foreach (var link in EntityManager.GetBuffer<ConnectedEdge>(node, true))
            {
                Entity edge = link.m_Edge;
                if ((edge.Index != start && edge.Index != end) || !IsBuildingOwned(edge)) continue;
                startInside |= edge.Index == start;
                endInside |= edge.Index == end;
            }
            return startInside && endInside;
        }
    }
}
