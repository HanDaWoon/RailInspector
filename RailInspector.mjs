/*!
 * Cities: Skylines II UI Module
 *
 * Id: RailInspector
 * Author: RailInspector
 * Version: 1.9.3
 * Dependencies:
 */
const { createElement: h, useState, useMemo, useEffect, useRef } = window.React;
const { bindValue, useValue, trigger } = window["cs2/api"];
const { FloatingButton, Tooltip } = window["cs2/ui"];
const railInspectionIcon = "coui://ui-mods/RailInspectorTrack.svg";
const group = "RailInspector";
const koreanBinding = bindValue(group, "korean", false);
const reportBinding = bindValue(group, "report", "{}");
const editBinding = bindValue(group, "preview", "{}");
const undoBinding = bindValue(group, "canUndo", false);
const batchBinding = bindValue(group, "batchStatus", "");
const repairStatusBinding = bindValue(group, "repairStatus", "");
const labelsBinding = bindValue(group, "nodeLabels", "[]");
const targetsBinding = bindValue(group, "hitTargets", "{}");
const pickBinding = bindValue(group, "mapPick", "{}");
const manualBinding = bindValue(group, "manualGrade", "{}");
const manualTargetsBinding = bindValue(group, "manualGradeTargets", "[]");
const speedBinding = bindValue(group, "speedControl", "{}");
const routeSpeedBinding = bindValue(group, "routeSpeed", "{}");
const overridesBinding = bindValue(group, "speedOverrides", "[]");
const railVehicleTypes = [
    { id: "tram", label: "기본 트램", binding: bindValue(group, "tramPerformance", "{}"), set: "setTramPerformance", reset: "resetTramPerformance" },
    { id: "train", label: "기본 여객열차", binding: bindValue(group, "trainPerformance", "{}"), set: "setTrainPerformance", reset: "resetTrainPerformance" }
];
const lineTrackSpeedsBinding = bindValue(group, "lineTrackSpeeds", "{}");
const crossoverBinding = bindValue(group, "crossoverEnabled", true);
const crossoverCountBinding = bindValue(group, "crossoverCount", 0);
const crossoverMapCountBinding = bindValue(group, "crossoverMapCount", -1);
const crossoverMapOrdinalBinding = bindValue(group, "crossoverMapOrdinal", 0);
const pageSize = 5;
const gradeKinds = ["급경사", "경사 급변", "수직 굴곡 감속"];

// Controls and finding labels share a translation table. Finding and filter keys stay stable.
const english = {
    "기본 트램": "Base-game trams",
    "기본 여객열차": "Base-game passenger trains",
    "급경사": "Steep grade",
    "경사 급변": "Abrupt grade change",
    "수직 굴곡 감속": "Vertical curve slowdown",
    "현재 적용값 · 최고속도 ": "Applied values · top speed ",
    " km/h · 가속도 ": " km/h · acceleration ",
    " · 제동력 ": " · braking ",
    "차량 모델을 불러오는 중입니다.": "Loading vehicle models.",
    "이 차량 설정은 모든 도시에 적용됩니다. 실제 속도는 선로 제한과 곡선, 정차의 영향을 받습니다.": "These vehicle settings apply to every city. Track limits, curves, and stops affect actual speed.",
    "수정하지 않은 항목에는 저장한 목표값이 표시됩니다.": "Unedited fields show the saved targets.",
    "차량 최고속도 (km/h)": "Vehicle top speed (km/h)",
    "가속도 (m/s²)": "Acceleration (m/s²)",
    "제동력 직접 조절": "Override braking",
    "제동력 (m/s²)": "Braking (m/s²)",
    "현재 ": "Current: ",
    "최고속도는 1~1000 사이의 숫자를 입력하세요.": "Enter a top speed from 1 to 1000.",
    "가속도는 0.1~100 사이의 숫자를 입력하세요.": "Enter acceleration from 0.1 to 100.",
    "제동력은 0.1~100 사이의 숫자를 입력하세요.": "Enter braking from 0.1 to 100.",
    "적용": "Apply",
    "기본값 복원": "Restore defaults",
    "철도 차량 성능": "Rail vehicle performance",
    "접기": "Collapse",
    "조정": "Adjust",
    "차종": "Vehicle type",
    "미확인": "Unknown",
    "노선 선로 제한": "Track speed limits by line",
    "보기": "Show",
    "트램·기차 노선 ": "Tram and train lines: ",
    "개": "",
    "새로고침": "Refresh",
    "노선 선택": "Select line",
    "트램": "Tram",
    "기차": "Train",
    "기준 차량 최고속도": "Reference vehicle top speed",
    "가장 낮은 선로 제한": "Lowest track speed limit",
    "차량 최고속도보다 제한이 낮은 주행선": "Lanes below vehicle top speed",
    "도로 위 트램 주행선": "Street-running tram lanes",
    "이 노선에서 제한이 조정된 주행선": "Lanes adjusted for this line",
    "차량 최고속도 따라가기": "Match vehicle top speed",
    " · 켜짐": " · On",
    " · 꺼짐": " · Off",
    "차량 최고속도가 바뀌면 더 낮은 선로 제한을 맞춰 올립니다. 같은 선로를 쓰는 다른 노선에도 적용됩니다.": "Raises lower track limits to match changes in vehicle top speed. Other lines sharing the track are also affected.",
    " 자동차 제한속도는 별도로 적용됩니다.": " Car speed limits are managed separately.",
    "전용 선로에 맞추기": "Match on dedicated tracks",
    "도로 위 선로까지 맞추기": "Also match on street tracks",
    "따라가기 해제·복원": "Stop matching and restore",
    "주행선별로 다름": "Varies by lane",
    "선택 구간에 굴곡 반영률만 적용": "Curve factor for the selection",
    "선택 주행선의 굴곡 반영률": "Curve factor for the selected lane",
    "예상 상한 (km/h)": "Estimated limit (km/h)",
    " 기본": " default",
    " 미반영": " disabled",
    "미산정": "Unavailable",
    " (현재)": " (current)",
    ", 예상 속도 상한 ": ", estimated speed limit ",
    ", 예상 속도 상한 미산정": ", estimated speed limit unavailable",
    ", 변경 대상 주행선 ": ", affected lanes: ",
    "한 칸 줄이기": "Remove one section",
    "선택 구간 조정": "Adjust selected section",
    "목록으로": "Back to list",
    "선택 구간 길이 ": "Selected length: ",
    "선택 구간 경사 적용": "Apply grade to selection",
    "고정 시작점": "Fixed start",
    "고정 끝점": "Fixed end",
    "높이 조정": "Adjust elevation",
    "지도나 아래의 + 노드를 눌러 구간을 늘리세요.": "Choose a + node on the map or below to extend the selection.",
    "시작점 쪽": "Start side",
    "끝점 쪽": "End side",
    "전체": "All",
    "모두": "All",
    "공용": "Shared",
    "급커브": "Sharp curve",
    "곡선 감속": "Curve slowdown",
    "높이 단차": "Elevation step",
    "곡선": "Curves",
    "높이·경사": "Elevation and grade",
    "예정 정차": "Scheduled stop",
    "선로·운행 관리": "Rail Operations",
    "닫기": "Close",
    "건넘선 본선 속도": "Mainline crossover speed",
    " · 적용 주행선 ": " · Adjusted lanes: ",
    "켜짐": "On",
    "꺼짐": "Off",
    "보정된 건넘선 지도": "Adjusted crossover map",
    "보정된 건넘선 지도 표시": "Show adjusted crossover map",
    "숨기기": "Hide",
    "표시": "Show",
    "지하철": "Subway",
    "보정 주행선 ": "Adjusted lanes: ",
    "가까운 곳": "Nearest",
    "이전": "Previous",
    "다음": "Next",
    "정비 후보": "Repair candidates",
    "운행 참고": "Operating notes",
    "곡선·기타": "Curves and other",
    "일반 선로": "Ordinary tracks",
    "합류·분기": "Merges and branches",
    "검사한 선로 ": "Lanes scanned: ",
    "선로 검사 중…": "Scanning tracks…",
    "다시 검사": "Rescan",
    "곡선 속도 상한": "Curve speed limit",
    " · 복선": " · Paired tracks",
    "두 주행선 중 더 심한 쪽의 진단값": "Measurement from the more severe of the two lane findings",
    "선택한 조건에 해당하는 운행 참고 항목이 없습니다.": "No operating notes match these filters.",
    "검사할 건물 외부 트램·기차 선로가 없습니다.": "No tram or train tracks outside buildings were found.",
    "이 분류에서 진단 기준을 넘는 구간이 없습니다.": "No findings in this category meet the review thresholds.",
    "지도 표시 켜짐": "Map markers on",
    "지도 표시 꺼짐": "Map markers off",
    "● 운행 참고": "● Operating notes",
    "● 정비 후보": "● Repair candidates",
    "⊕ 편집 노드": "⊕ Edit node",
    "복선 주행선 선택": "Select lane in pair",
    "주행선 ": "Lane ",
    "양 끝 노드": "Endpoint nodes",
    "편집 노드": "Edit nodes",
    "선택 해제": "Clear selection",
    "편집할 네트워크 노드를 찾지 못했습니다.": "No editable network node was found.",
    "표시한 경로의 굴곡입니다. 평행 선로 사이의 건넘선이라면 두 분기점을 선로 길이 방향으로 더 멀리 두고 완만한 S자로 연결하세요.": "The marker shows a curve on this path. For a crossover between parallel tracks, increase the distance between the two switches along the tracks and connect them with a gentle S-curve.",
    "하늘색 점선이 높이를 조정할 선로 범위입니다.": "The blue dashed line shows the tracks whose elevation will change.",
    "이 구간 경사 고르게": "Smooth grade in this section",
    "이 구간 자동 수정": "Repair this section",
    "노드 선택으로 경사 맞추기": "Choose nodes to grade",
    "노드로 조정 구간 선택": "Choose nodes to adjust",
    "굴곡 반영률 조정 구간 ": "Sections with a curve override: ",
    "개 ": "",
    "도시 전체 경사 고르게": "Smooth grades across city",
    "도시 전체 자동 수정": "Repair tracks across city",
    "남은 일괄 수정 중단": "Stop remaining batch repairs",
    "마지막 작업 되돌리기": "Undo last repair",
    "속도는 직선과 현재 선형에서의 예상 상한입니다. 역 정차를 위한 제동과 실제 운행 속도는 별도로 봐야 합니다.": "Speeds are estimated limits on straight and current track geometry. Station braking and actual operating speeds are separate.",
    "편집 노드 #": "Edit node #",
    "이 선로의 진단 선택": "Select the finding on this track",
    "+ 노드 #": "+ Node #",
    "패널에서 추가 #": "Add in panel #",
    "고정 시작점 #": "Fixed start #",
    "고정 끝점 #": "Fixed end #",
    "높이 조정 #": "Adjust elevation #",
    "노드 #": "Node #",
    "주행선 감속값": "Stored lane slowdown",
};
const koreanText = key => key;
const englishText = key => Object.prototype.hasOwnProperty.call(english, key) ? english[key] : key;
const useTranslator = () => useValue(koreanBinding) ? koreanText : englishText;

function readBinding(raw, fallback) {
    if (!raw) return fallback;
    try {
        const value = JSON.parse(raw);
        return value && typeof value === "object" && Array.isArray(value) === Array.isArray(fallback) ? value : fallback;
    } catch {
        return fallback;
    }
}

function isFinding(row) {
    return row && typeof row.kind === "string" && typeof row.rail === "string";
}

function button(label, click, className, disabled = false) {
    return h("button", { type: "button", className: className + (disabled ? " ri-disabled" : ""),
        onClick: disabled ? undefined : click, disabled }, label);
}

function extendGrade(route, node) {
    trigger(group, "extendManualGrade", route.version, route.revision, node.side < 0 ? -node.id : node.id);
}

function VehiclePerformanceEditor({ vehicle, visible }) {
    const t = useTranslator();
    const raw = useValue(vehicle.binding);
    const { available, speed, acceleration, braking, savedSpeed, savedAcceleration, savedBraking,
        custom, customBraking = false, needsSync, status } =
        useMemo(() => readBinding(raw, {}), [raw]);
    const [draft, setDraft] = useState({});
    const submitted = useRef(null);
    const validTarget = (value, min, max) => Number.isFinite(value) && value >= min && value <= max;
    const useSavedTargets = custom && needsSync && validTarget(savedSpeed, 1, 1000) && validTarget(savedAcceleration, 0.1, 100) &&
        (!customBraking || validTarget(savedBraking, 0.1, 100));
    const speedText = draft.speed ?? String((useSavedTargets ? savedSpeed : speed) ?? "");
    const accelerationText = draft.acceleration ?? String((useSavedTargets ? savedAcceleration : acceleration) ?? "");
    const brakingText = draft.braking ?? String((useSavedTargets && customBraking ? savedBraking : braking) ?? "");
    const useBraking = draft.customBraking ?? customBraking;

    function readNumber(value, min, max) {
        if (!/^(?:\d+(?:\.\d*)?|\.\d+)$/.test(value.trim())) return NaN;
        const number = Number(value);
        return number >= min && number <= max ? number : NaN;
    }
    function sameSpeed(first, second) {
        // The simulation converts km/h to m/s and back using 32-bit floats.
        return Math.abs(first - second) <= 2e-7 * Math.max(Math.abs(first), Math.abs(second));
    }
    const newSpeed = readNumber(speedText, 1, 1000);
    const newAcceleration = readNumber(accelerationText, 0.1, 100);
    const newBraking = useBraking ? readNumber(brakingText, 0.1, 100) : 0;
    const valid = Number.isFinite(newSpeed) && Number.isFinite(newAcceleration) && Number.isFinite(newBraking);
    const changed = needsSync || !sameSpeed(newSpeed, speed) || Math.fround(newAcceleration) !== Math.fround(acceleration) ||
        useBraking !== customBraking || (useBraking && Math.fround(newBraking) !== Math.fround(braking));

    useEffect(() => {
        const request = submitted.current;
        if (!available) {
            submitted.current = null;
            setDraft({});
        } else if (request && !needsSync && sameSpeed(speed, request.speed) &&
            Math.fround(acceleration) === Math.fround(request.acceleration) && customBraking === (request.braking > 0) &&
            (!customBraking || Math.fround(braking) === Math.fround(request.braking))) {
            setDraft(previous => {
                const next = { ...previous };
                for (const key of Object.keys(request.draft)) {
                    if (next[key] === request.draft[key]) delete next[key];
                }
                return next;
            });
            submitted.current = null;
        }
    }, [available, speed, acceleration, braking, customBraking, needsSync]);

    function apply() {
        if (!available || !valid || !changed) return;
        submitted.current = { draft, speed: newSpeed, acceleration: newAcceleration, braking: newBraking };
        trigger(group, vehicle.set, newSpeed, newAcceleration, newBraking);
    }
    function reset() {
        submitted.current = null;
        setDraft({});
        trigger(group, vehicle.reset);
    }
    function field(key, label, value, invalid) {
        return h("label", { className: "ri-tram-field" }, h("span", null, label),
            h("input", { type: "text", inputMode: "decimal", value, "aria-label": label, "aria-invalid": invalid,
                onInput: event => {
                    const text = event.currentTarget.value;
                    setDraft(previous => ({ ...previous, [key]: text }));
                },
                onKeyDown: event => {
                    event.stopPropagation();
                    if (event.key === "Enter") {
                        event.preventDefault();
                        apply();
                    }
                } }));
    }
    if (!visible) return null;
    let vehicleStatus = status;
    if (!vehicleStatus && !available) vehicleStatus = t("차량 모델을 불러오는 중입니다.");
    if (!vehicleStatus && available && custom && !needsSync) {
        vehicleStatus = t("현재 적용값 · 최고속도 ") + speed + t(" km/h · 가속도 ") + acceleration + " m/s²" +
            (customBraking ? t(" · 제동력 ") + braking + " m/s²" : "");
    }
    return h("div", { className: "ri-tram-settings" },
        available && h("div", { className: "ri-note" }, t("이 차량 설정은 모든 도시에 적용됩니다. 실제 속도는 선로 제한과 곡선, 정차의 영향을 받습니다.")),
        available && useSavedTargets && h("div", { className: "ri-note" },
            t("수정하지 않은 항목에는 저장한 목표값이 표시됩니다.")),
        available && h("div", { className: "ri-tram-fields" },
            field("speed", t("차량 최고속도 (km/h)"), speedText, !Number.isFinite(newSpeed)),
            field("acceleration", t("가속도 (m/s²)"), accelerationText, !Number.isFinite(newAcceleration))),
        available && h("div", { className: "ri-braking" },
            h("button", { type: "button", role: "checkbox", "aria-checked": useBraking, className: "ri-braking-check",
                onClick: () => setDraft(previous => ({ ...previous, customBraking: !useBraking })) },
                h("span", { className: "ri-check-box", "aria-hidden": true }, useBraking ? "✓" : ""), t("제동력 직접 조절")),
            useBraking ? field("braking", t("제동력 (m/s²)"), brakingText, !Number.isFinite(newBraking)) :
                Number.isFinite(braking) && h("span", { className: "ri-braking-value" }, t("현재 ") + braking + " m/s²")),
        available && !valid && h("div", { className: "ri-tram-error", role: "status" },
            !Number.isFinite(newSpeed) ? t("최고속도는 1~1000 사이의 숫자를 입력하세요.") :
            !Number.isFinite(newAcceleration) ? t("가속도는 0.1~100 사이의 숫자를 입력하세요.") : t("제동력은 0.1~100 사이의 숫자를 입력하세요.")),
        available && h("div", { className: "ri-tram-actions" },
            button(t("적용"), apply, "ri-primary", !valid || !changed),
            button(t("기본값 복원"), reset, "ri-action", !custom && !Object.keys(draft).length)),
        vehicleStatus && h("div", { className: "ri-note", role: "status" }, vehicleStatus));
}

function RailVehiclePerformance() {
    const t = useTranslator();
    const [expanded, setExpanded] = useState(false);
    const [vehicleId, setVehicleId] = useState("tram");
    return h("div", { className: "ri-tram" },
        h("button", { type: "button", className: "ri-tram-toggle", "aria-expanded": expanded,
            onClick: () => setExpanded(!expanded) }, h("strong", null, t("철도 차량 성능")),
            h("span", null, expanded ? t("접기") : t("조정"))),
        expanded && h("div", { className: "ri-vehicle-tabs", role: "group", "aria-label": t("차종") },
            railVehicleTypes.map(vehicle => h("button", { key: vehicle.id, type: "button",
                className: "ri-tab" + (vehicle.id === vehicleId ? " ri-active" : ""),
                "aria-pressed": vehicle.id === vehicleId, onClick: () => setVehicleId(vehicle.id) }, t(vehicle.label)))),
        railVehicleTypes.map(vehicle => h(VehiclePerformanceEditor, {
            key: vehicle.id, vehicle, visible: expanded && vehicle.id === vehicleId })));
}

function LineTrackSpeeds() {
    const t = useTranslator();
    const raw = useValue(lineTrackSpeedsBinding);
    const { lines = [], selected, selectedVersion, target, minimum, lower, count, road, owned, follow, includeRoad, status } =
        useMemo(() => readBinding(raw, {}), [raw]);
    const [expanded, setExpanded] = useState(false);
    const selectedLine = lines.find(line => line.id === selected && line.version === selectedVersion);

    useEffect(() => {
        if (!expanded) return;
        trigger(group, "showSpeedLines", true);
        return () => trigger(group, "showSpeedLines", false);
    }, [expanded]);

    function formatSpeed(value) {
        return Number.isFinite(value) ? Number(value.toFixed(2)) + " km/h" : t("미확인");
    }
    function ruleButton(mode, label) {
        const active = follow && (includeRoad ? 2 : 1) === mode;
        const disabled = active || !Number.isFinite(target) || target <= 0;
        return h("button", { type: "button", disabled, "aria-pressed": !!active,
            className: "ri-line-rule" + (active ? " ri-current" : disabled ? " ri-disabled" : ""),
            onClick: () => trigger(group, "setLineSpeedRule", selected, selectedVersion, mode) }, label);
    }
    return h("div", { className: "ri-tram" },
        h("button", { type: "button", className: "ri-tram-toggle", "aria-expanded": expanded,
            onClick: () => setExpanded(!expanded) }, h("strong", null, t("노선 선로 제한")),
            h("span", null, expanded ? t("접기") : t("보기"))),
        expanded && h("div", { className: "ri-tram-settings" },
            h("div", { className: "ri-line-head" }, h("span", null, t("트램·기차 노선 ") + lines.length + t("개")),
                button(t("새로고침"), () => trigger(group, "refreshSpeedLines"), "ri-action")),
            lines.length > 0 && h("div", { className: "ri-line-list", role: "group", "aria-label": t("노선 선택") },
                lines.map(line => h("button", { key: line.id + "-" + line.version, type: "button",
                    className: "ri-line-option" + (line === selectedLine ? " ri-current" : ""),
                    "aria-pressed": line === selectedLine, onClick: () => trigger(group, "selectSpeedLine", line.id, line.version) },
                    h("span", null, line.label), h("small", null, line.kind === "tram" ? t("트램") : t("기차"))))),
            selectedLine && h("div", { className: "ri-line-stats" },
                h("strong", null, selectedLine.label),
                h("div", null, h("span", null, t("기준 차량 최고속도")), h("span", null, formatSpeed(target))),
                h("div", null, h("span", null, t("가장 낮은 선로 제한")), h("span", null, formatSpeed(minimum))),
                h("div", null, h("span", null, t("차량 최고속도보다 제한이 낮은 주행선")),
                    h("span", null, Number.isInteger(lower) && Number.isInteger(count) ? lower + " / " + count + t("개") : t("미확인"))),
                selectedLine.kind === "tram" && Number.isInteger(road) && h("div", null,
                    h("span", null, t("도로 위 트램 주행선")), h("span", null, road + t("개"))),
                follow && Number.isInteger(owned) && h("div", null,
                    h("span", null, t("이 노선에서 제한이 조정된 주행선")), h("span", null, owned + t("개")))),
            selectedLine && h("div", { className: "ri-line-rules" },
                h("strong", null, t("차량 최고속도 따라가기") + (follow ? t(" · 켜짐") : t(" · 꺼짐"))),
                h("div", { className: "ri-note" }, t("차량 최고속도가 바뀌면 더 낮은 선로 제한을 맞춰 올립니다. 같은 선로를 쓰는 다른 노선에도 적용됩니다.") +
                    (selectedLine.kind === "tram" ? t(" 자동차 제한속도는 별도로 적용됩니다.") : "")),
                ruleButton(1, t("전용 선로에 맞추기")),
                selectedLine.kind === "tram" && ruleButton(2, t("도로 위 선로까지 맞추기")),
                button(t("따라가기 해제·복원"), () => trigger(group, "setLineSpeedRule", selected, selectedVersion, 0), "ri-action", !follow)),
            status && h("div", { className: "ri-note", role: "status" }, status)));
}

function SpeedControl({ speed, busy, wholeRoute }) {
    const t = useTranslator();
    const options = speed.options || [];
    const hasOptions = speed.available && options.length > 0;
    const current = Number.isInteger(speed.factor) && speed.factor >= 0 ? speed.factor + "%" : t("주행선별로 다름");
    return h("div", { className: "ri-speed" },
        h("strong", null, wholeRoute ? t("선택 구간에 굴곡 반영률만 적용") : t("선택 주행선의 굴곡 반영률")),
        speed.detail && h("div", { className: "ri-note" }, speed.detail),
        hasOptions && h("div", { className: "ri-speed-caption" },
            h("span", null, t("현재 ") + current), h("span", null, t("예상 상한 (km/h)"))),
        hasOptions && h("div", { className: "ri-speed-options" },
            ...options.map(({ factor, cap, enabled, count }) => {
                const selected = speed.factor === factor;
                const disabled = busy || !enabled || selected;
                const label = factor + "%" + (factor === 100 ? t(" 기본") : factor === 0 ? t(" 미반영") : "");
                const estimate = Number.isFinite(cap) ? String(Math.round(cap * 10) / 10) : t("미산정");
                const description = label + (selected ? t(" (현재)") : "") +
                    (Number.isFinite(cap) ? t(", 예상 속도 상한 ") + estimate + " km/h" : t(", 예상 속도 상한 미산정")) +
                    (wholeRoute && Number.isInteger(count) ? t(", 변경 대상 주행선 ") + count + t("개") : "");
                return h("button", { key: factor, type: "button", "aria-pressed": selected, disabled,
                    className: "ri-speed-option" + (selected ? " ri-active" : "") + (disabled ? " ri-disabled" : ""),
                    title: description, "aria-label": description,
                    onClick: disabled ? undefined : () => wholeRoute ? trigger(group, "setRouteSpeedFactor", speed.version, speed.revision, factor)
                        : trigger(group, "setSpeedFactor", speed.version, speed.index, factor) },
                    h("strong", null, label), h("span", null, estimate));
            })));
}

function ManualGradePanel({ route, row, cancel, busy }) {
    const t = useTranslator();
    const { version, revision, nodes = [], options = [] } = route;
    const speedRaw = useValue(routeSpeedBinding);
    const speed = useMemo(() => readBinding(speedRaw, {}), [speedRaw]);
    const showSpeed = speed.version === version && speed.revision === revision && speed.index === route.index;
    function endControl(side, label, canTrim) {
        const choices = options.filter(node => node.side === side);
        if (!canTrim && !choices.length) return null;
        return h("div", { className: "ri-route-options" },
            h("strong", null, label),
            ...choices.map(node => h("button", { type: "button", key: node.id, className: "ri-node-link" + (busy ? " ri-disabled" : ""),
                disabled: busy, onClick: () => extendGrade(route, node) }, "+ #" + node.id)),
            canTrim && button(t("한 칸 줄이기"), () => trigger(group, "trimManualGrade", version, revision, side), "ri-action", busy));
    }
    function heights(node) {
        if (!Number.isFinite(node.y)) return "";
        if (Number.isFinite(node.afterY) && Math.abs(node.afterY - node.y) >= 0.005)
            return node.y.toFixed(2) + " → " + node.afterY.toFixed(2) + " m";
        return node.y.toFixed(2) + " m";
    }
    return h("section", { className: "ri-panel" },
        h("div", { className: "ri-head" }, h("strong", null, t("선택 구간 조정")), button(t("목록으로"), cancel, "ri-action")),
        h("div", { className: "ri-head ri-route-source" }, h("span", null, row.rail + " · " + row.kind), h("strong", null, row.measure)),
        Number.isFinite(route.lengthMeters) && h("div", { className: "ri-route-length" }, t("선택 구간 길이 ") + route.lengthMeters.toFixed(1) + " m"),
        route.detail && h("div", { className: "ri-note ri-route-preview" + (route.enabled ? "" : " ri-route-reason"), role: "status" }, route.detail),
        route.enabled && button(t("선택 구간 경사 적용"), () => trigger(group, "applyManualGrade", version, revision), "ri-primary ri-apply-grade", busy),
        ...nodes.map((node, i) => h("div", { key: node.id, className: "ri-route-node" },
            h("span", null, i === 0 ? t("고정 시작점") : i === nodes.length - 1 ? t("고정 끝점") : t("높이 조정")),
            h("strong", null, "#" + node.id),
            h("span", null, heights(node)))),
        options.length > 0 && h("div", { className: "ri-note" }, t("지도나 아래의 + 노드를 눌러 구간을 늘리세요.")),
        endControl(-1, t("시작점 쪽"), route.canTrimStart),
        endControl(1, t("끝점 쪽"), route.canTrimEnd),
        showSpeed && h(SpeedControl, { speed, busy, wholeRoute: true }));
}

function Inspector() {
    const t = useTranslator();
    const [open, setOpen] = useState(false);
    const [rail, setRail] = useState("전체");
    const [category, setCategory] = useState("모두");
    const [junction, setJunction] = useState(false);
    const [info, setInfo] = useState(false);
    const [infoKind, setInfoKind] = useState("전체");
    const [page, setPage] = useState(0);
    const [selection, select] = useState(null);
    const [mapVisible, setMapVisible] = useState(true);
    const [crossoverFilter, setCrossoverFilter] = useState("all");
    const [showOverrides, setShowOverrides] = useState(false);
    const raw = useValue(reportBinding);
    const editRaw = useValue(editBinding);
    const manualRaw = useValue(manualBinding);
    const speedRaw = useValue(speedBinding);
    const overridesRaw = useValue(overridesBinding);
    const crossoverEnabled = useValue(crossoverBinding);
    const crossoverCount = useValue(crossoverCountBinding);
    const mappedCount = useValue(crossoverMapCountBinding);
    const mappedOrdinal = useValue(crossoverMapOrdinalBinding);
    const crossoverMapVisible = mappedCount >= 0;
    const pickRaw = useValue(pickBinding);
    const consumedPick = useRef(pickRaw);
    const canUndo = useValue(undoBinding);
    const status = useValue(batchBinding);
    const repairStatus = useValue(repairStatusBinding);
    const report = useMemo(() => readBinding(raw, {}), [raw]);
    const edit = useMemo(() => readBinding(editRaw, {}), [editRaw]);
    const manual = useMemo(() => readBinding(manualRaw, {}), [manualRaw]);
    const speed = useMemo(() => readBinding(speedRaw, {}), [speedRaw]);
    const overrides = useMemo(() => readBinding(overridesRaw, []), [overridesRaw]);
    const generation = report.generation;
    const generationRef = useRef(generation);
    generationRef.current = generation;
    const items = Array.isArray(report.items) ? report.items : undefined;
    const groups = useMemo(() => {
        const ordinary = [], switches = [], operating = [];
        (items || []).forEach((r, i) => {
            if (!isFinding(r) || r.pairPrimary != null) return;
            if (rail !== "전체" && rail !== r.rail && r.rail !== "공용") return;
            if (!r.review) {
                operating.push(i);
                return;
            }
            const bend = r.kind === "급커브" || r.kind === "곡선 감속";
            const grade = r.kind === "높이 단차" || gradeKinds.includes(r.kind);
            if ((category === "곡선" && !bend) || (category === "높이·경사" && !grade)) return;
            (r.junction ? switches : ordinary).push(i);
        });
        return [ordinary, switches, operating];
    }, [items, rail, category]);
    const filtered = useMemo(() => {
        if (!info) return groups[junction ? 1 : 0];
        if (infoKind === "전체") return groups[2];
        return groups[2].filter(i => (items[i].kind === "예정 정차") === (infoKind === "예정 정차"));
    }, [groups, junction, info, infoKind, items]);
    const encoded = useMemo(() => JSON.stringify(filtered), [filtered]);
    const selected = selection && selection.generation === generation && isFinding(items?.[selection.index]) ? selection.index : -1;
    const pairPrimary = items?.[selected]?.pairPrimary;
    const selectedPrimary = isFinding(items?.[pairPrimary]) ? pairPrimary : selected;
    const active = selected >= 0 && edit.version === generation && edit.index === selected;
    const speedCurrent = selected >= 0 && speed.version === generation && speed.index === selected;
    const manualActive = open && selected >= 0 && manual.version === generation && manual.index === selected;
    const pages = Math.max(1, Math.ceil(filtered.length / pageSize));
    const current = Math.min(page, pages - 1);

    useEffect(() => {
        if (pickRaw === consumedPick.current) return;
        consumedPick.current = pickRaw;
        const pick = readBinding(pickRaw, {});
        if (!open || !mapVisible || manualActive || pick.version !== generation) return;
        const position = filtered.indexOf(items?.[pick.index]?.pairPrimary ?? pick.index);
        if (position < 0) return;
        setPage(Math.floor(position / pageSize));
        select({ generation, index: pick.index, node: pick.node });
    }, [pickRaw, generation, items, filtered, open, mapVisible, manualActive]);

    useEffect(() => {
        if (manual.version !== undefined && !manualActive)
            trigger(group, "cancelManualGrade", manual.version);
    }, [manual.version, manual.index, manualActive]);

    useEffect(() => {
        if (generation !== undefined) {
            const visible = open && mapVisible;
            trigger(group, "markers", generation, visible ? encoded : "[]", visible ? selected : -1);
        }
    }, [generation, encoded, open, mapVisible, selected]);
    useEffect(() => {
        if (crossoverMapVisible)
            trigger(group, "showCrossoverMap", open && !manualActive ? crossoverFilter : "");
    }, [crossoverMapVisible, crossoverFilter, open, manualActive]);
    useEffect(() => () => {
        trigger(group, "showCrossoverMap", "");
        if (generationRef.current !== undefined) {
            trigger(group, "cancelManualGrade", generationRef.current);
            trigger(group, "markers", generationRef.current, "[]", -1);
        }
    }, []);

    function scan() {
        select(null);
        setPage(0);
        trigger(group, "scan");
    }
    function changeFilter(set, value) {
        set(value);
        setPage(0);
        select(null);
    }
    function filterButtons(options, value, set) {
        return options.map(name => h("button", { key: name, type: "button",
            className: "ri-filter" + (value === name ? " ri-active" : ""),
            "aria-pressed": value === name,
            onClick: () => changeFilter(set, name) }, t(name)));
    }
    function locate(index) {
        setMapVisible(true);
        select({ generation, index });
        trigger(group, "locate", generation, index);
    }
    function focusNode(id) {
        if (!mapVisible) {
            trigger(group, "markers", generation, encoded, selected);
            setMapVisible(true);
        }
        select({ generation, index: selected, node: id });
        trigger(group, "focusNode", generation, selected, id);
    }
    function movePage(next) {
        select(null);
        setPage(next);
    }
    function beginManualGrade() {
        if (!mapVisible) trigger(group, "markers", generation, encoded, selected);
        setMapVisible(true);
        trigger(group, "beginManualGrade", generation, selected, selection.node || 0);
    }
    const nodes = active && Array.isArray(edit.nodes) ? edit.nodes : [];
    const selectedRow = active && items && items[selected];
    const pairOther = items?.[selectedPrimary]?.pairOther;
    const selectedPair = isFinding(items?.[pairOther]) ? pairOther : undefined;
    const tab = (isJunction, label) => button(label + " " + groups[isJunction ? 1 : 0].length,
        () => changeFilter(setJunction, isJunction), "ri-tab" + (junction === isJunction ? " ri-active" : ""));

    function toggleInspector() {
        if (!open) {
            setInfo(false);
            setJunction(false);
            select(null);
            setPage(0);
            if (!status) trigger(group, "scan");
        }
        setOpen(!open);
    }
    return h("div", { className: "ri-anchor" },
        h(Tooltip, { tooltip: t("선로·운행 관리"), direction: "down" },
            h(FloatingButton, { src: railInspectionIcon, "aria-label": t("선로·운행 관리"), "aria-expanded": open,
                selected: open, onSelect: toggleInspector })),
        manualActive && items && h(ManualGradePanel, { route: manual, row: items[selected], busy: !!status,
            cancel: () => trigger(group, "cancelManualGrade", generation) }),
        open && !manualActive && h("section", { className: "ri-panel" },
            h("div", { className: "ri-head" }, h("strong", null, t("선로·운행 관리")), button(t("닫기"), () => setOpen(false), "ri-action")),
            h(RailVehiclePerformance),
            h(LineTrackSpeeds),
            h("div", { className: "ri-head ri-count" }, h("span", null, t("건넘선 본선 속도") + (crossoverEnabled ? t(" · 적용 주행선 ") + crossoverCount + t("개") : "")),
                h("button", { type: "button", className: "ri-action", "aria-pressed": crossoverEnabled,
                    "aria-label": t("건넘선 본선 속도"), onClick: () => trigger(group, "setCrossoverEnabled", !crossoverEnabled) }, crossoverEnabled ? t("켜짐") : t("꺼짐"))),
            crossoverEnabled && h("div", { className: "ri-head ri-count" },
                h("span", { className: crossoverMapVisible ? "ri-crossover" : undefined }, t("보정된 건넘선 지도")),
                h("button", { type: "button", className: "ri-action", "aria-pressed": crossoverMapVisible,
                    "aria-label": t("보정된 건넘선 지도 표시"), onClick: () => trigger(group, "showCrossoverMap", crossoverMapVisible ? "" : crossoverFilter) },
                    crossoverMapVisible ? t("숨기기") : t("표시"))),
            crossoverMapVisible && h("div", { className: "ri-filters" },
                ...[["all", t("전체")], ["train", t("기차")], ["subway", t("지하철")], ["tram", t("트램")]].map(([mode, label]) =>
                    h("button", { key: mode, type: "button", className: "ri-filter" + (mode === crossoverFilter ? " ri-active" : ""),
                        "aria-pressed": mode === crossoverFilter, onClick: () => setCrossoverFilter(mode) }, label))),
            crossoverMapVisible && h("div", { className: "ri-head ri-count ri-crossover-navigation" },
                h("span", null, t("보정 주행선 ") + (mappedOrdinal > 0 ? mappedOrdinal + " / " : "") + mappedCount + t("개")),
                h("div", null,
                    button(t("가까운 곳"), () => trigger(group, "locateCrossover", 0), "ri-action", mappedCount === 0),
                    button(t("이전"), () => trigger(group, "locateCrossover", -1), "ri-action", mappedOrdinal === 0 || mappedCount < 2),
                    button(t("다음"), () => trigger(group, "locateCrossover", 1), "ri-action", mappedOrdinal === 0 || mappedCount < 2))),
            (status || repairStatus) && h("div", { className: "ri-note ri-result", role: "status" }, status || repairStatus),
            h("div", { className: "ri-tabs ri-scope" },
                button(t("정비 후보"), () => changeFilter(setInfo, false), "ri-tab" + (!info ? " ri-active" : "")),
                button(t("운행 참고"), () => changeFilter(setInfo, true), "ri-tab" + (info ? " ri-active" : ""))),
            h("div", { className: "ri-filters" }, ...filterButtons(["전체", "트램", "기차"], rail, setRail),
                h("span", { className: "ri-spacer" }), ...(!info ? filterButtons(["모두", "곡선", "높이·경사"], category, setCategory) : [])),
            info ? h("div", { className: "ri-tabs" }, ...["전체", "예정 정차", "곡선·기타"].map(name => h("button", {
                key: name, type: "button", className: "ri-tab" + (infoKind === name ? " ri-active" : ""),
                onClick: () => changeFilter(setInfoKind, name) }, name))) :
                h("div", { className: "ri-tabs" }, tab(false, t("일반 선로")), tab(true, t("합류·분기"))),
            h("div", { className: "ri-head ri-count" }, h("span", null, items ? t("검사한 선로 ") + report.count + t("개") : report.error || t("선로 검사 중…")),
                button(t("다시 검사"), scan, "ri-action", !!status)),
            ...filtered.slice(current * pageSize, (current + 1) * pageSize).map(i => {
                const r = items[i];
                return h("button", { key: generation + "-" + i, type: "button",
                    className: "ri-row" + (selectedPrimary === i ? " ri-current" : ""),
                    onClick: () => locate(i) },
                    h("span", { className: "ri-row-title" }, h("strong", null, r.kind === "곡선 감속" ? (r.review ? t("급커브") : t("곡선 속도 상한")) : t(r.kind)),
                        h("span", { className: "ri-rail" }, t(r.rail) + (r.pairOther != null ? t(" · 복선") : ""))),
                    h("span", { className: "ri-value", title: r.pairOther != null ? t("두 주행선 중 더 심한 쪽의 진단값") : undefined }, r.measure));
            }),
            items && !filtered.length && h("div", { className: "ri-note" }, info ? t("선택한 조건에 해당하는 운행 참고 항목이 없습니다.") : report.count === 0
                ? t("검사할 건물 외부 트램·기차 선로가 없습니다.") : t("이 분류에서 진단 기준을 넘는 구간이 없습니다.")),
            pages > 1 && h("div", { className: "ri-pages" }, button(t("이전"), () => movePage(current - 1), "ri-action", current === 0),
                h("span", null, (current + 1) + " / " + pages), button(t("다음"), () => movePage(current + 1), "ri-action", current + 1 === pages)),
            filtered.length > 0 && h("div", { className: "ri-map" },
                button(mapVisible ? t("지도 표시 켜짐") : t("지도 표시 꺼짐"), () => setMapVisible(!mapVisible), "ri-action"),
                h("span", { className: info ? "ri-info" : junction ? "ri-switch" : "ri-fault" }, info ? t("● 운행 참고") : t("● 정비 후보")),
                !info && h("span", { className: "ri-node" }, t("⊕ 편집 노드"))),
            selectedRow && h("div", { className: "ri-detail" },
                selectedPair != null && h("div", { className: "ri-pair", role: "group", "aria-label": t("복선 주행선 선택") },
                    ...[selectedPrimary, selectedPair].map((index, lane) => h("button", {
                        key: index, type: "button", className: "ri-action" + (selected === index ? " ri-current" : ""),
                        "aria-pressed": selected === index, onClick: () => { if (selected !== index) locate(index); }
                    }, h("span", null, t("주행선 ") + (lane + 1)),
                    h("strong", { className: "ri-value" }, items[index].measure)))),
                h("div", { className: "ri-node-links" }, nodes.length > 0 && h("strong", null, nodes.length === 2 ? t("양 끝 노드") : t("편집 노드")),
                    ...nodes.map(id => h("button", { key: id, type: "button", className: "ri-node-link" + (selection.node === id ? " ri-picked" : ""),
                        "aria-pressed": selection.node === id,
                        onClick: () => focusNode(id) }, "#" + id)),
                    h("span", { className: "ri-spacer" }), button(t("선택 해제"), () => select(null), "ri-action")),
                selectedRow.review && !nodes.length && h("div", { className: "ri-note" }, t("편집할 네트워크 노드를 찾지 못했습니다.")),
                selectedRow.diagnosis && h("div", { className: "ri-note" }, selectedRow.diagnosis),
                selectedRow.review && selectedRow.junction && (selectedRow.kind === "급커브" || selectedRow.kind === "곡선 감속") &&
                    h("div", { className: "ri-note" }, t("표시한 경로의 굴곡입니다. 평행 선로 사이의 건넘선이라면 두 분기점을 선로 길이 방향으로 더 멀리 두고 완만한 S자로 연결하세요.")),
                edit.text && h("div", { className: "ri-note" }, edit.text),
                selectedRow.review && edit.enabled && gradeKinds.includes(selectedRow.kind) && mapVisible &&
                    h("div", { className: "ri-grade-guide" }, t("하늘색 점선이 높이를 조정할 선로 범위입니다.")),
                selectedRow.review && edit.enabled && button(gradeKinds.includes(selectedRow.kind) ? t("이 구간 경사 고르게") : t("이 구간 자동 수정"),
                    () => trigger(group, "repair", generation, selected), "ri-action", !!status),
                selectedRow.kind !== "예정 정차" && nodes.length > 0 &&
                    (gradeKinds.includes(selectedRow.kind) || selectedRow.kind === "높이 단차" || (speedCurrent && speed.available)) &&
                    button(gradeKinds.includes(selectedRow.kind) || selectedRow.kind === "높이 단차" ? t("노드 선택으로 경사 맞추기") : t("노드로 조정 구간 선택"),
                        beginManualGrade, "ri-primary ri-start-route", !!status),
                selectedRow.kind !== "예정 정차" && speedCurrent &&
                    h(SpeedControl, { speed, busy: !!status })),
            overrides.length > 0 && h("div", { className: "ri-overrides" },
                h("button", { type: "button", className: "ri-action", "aria-expanded": showOverrides,
                    onClick: () => setShowOverrides(!showOverrides) },
                    t("굴곡 반영률 조정 구간 ") + overrides.length + t("개 ") + (showOverrides ? t("접기") : t("보기"))),
                showOverrides && overrides.map(item => h("div", { key: item.id, className: "ri-override-row" },
                    h("span", null, item.label), h("strong", null, item.factor + "%"),
                    button(t("기본값 복원"), () => trigger(group, "restoreSpeedOverride", generation, item.id),
                        "ri-action", generation === undefined || !!status)))),
            !info && h("div", { className: "ri-batch" },
                button(t("도시 전체 경사 고르게"), () => trigger(group, "repairGrades", generation), "ri-primary",
                    !items?.some(r => isFinding(r) && r.review && gradeKinds.includes(r.kind)) || !!status),
                button(t("도시 전체 자동 수정"), () => trigger(group, "repairAll", generation), "ri-action", !items?.some(r => isFinding(r) && r.review) || !!status)),
            status && button(t("남은 일괄 수정 중단"), () => trigger(group, "stopBatch"), "ri-action"),
            canUndo && button(t("마지막 작업 되돌리기"), () => trigger(group, "undo"), "ri-action", !!status),
            h("div", { className: "ri-foot" }, t("속도는 직선과 현재 선형에서의 예상 상한입니다. 역 정차를 위한 제동과 실제 운행 속도는 별도로 봐야 합니다."))));
}

function stopMapEvent(event) {
    event.stopPropagation();
}

function pickAction(version, index, node) {
    return {
        onMouseDown: stopMapEvent,
        onMouseUp: stopMapEvent,
        onClick(event) {
            event.stopPropagation();
            trigger(group, "pickMarker", version, index, node);
        }
    };
}

function mapTarget(item, order, version, t) {
    const style = { left: item.x / 100 + "%", top: item.y / 100 + "%" };
    const line = item.x2 !== undefined && item.x2 !== null;
    if (line) {
        const dx = (item.x2 - item.x) * window.innerWidth / 10000;
        const dy = (item.y2 - item.y) * window.innerHeight / 10000;
        const height = Math.max(7, item.thick * window.innerHeight / 10000);
        style.width = Math.hypot(dx, dy) + "px";
        style.height = height + "px";
        style.marginTop = -height / 2 + "px";
        // Cohtml accepts degree rotations, including on spans pointing back to the left.
        style.transform = "rotate(" + Math.atan2(dy, dx) * 180 / Math.PI + "deg)";
    } else {
        const size = Math.max(14, item.size * window.innerHeight / 10000);
        style.width = style.height = size + "px";
    }
    return h("button", {
        key: "hit-" + order, type: "button", tabIndex: -1, style,
        className: "ri-hit " + (line ? "ri-hit-line" : item.node ? "ri-hit-node" : "ri-hit-point"),
        "aria-label": item.node ? t("편집 노드 #") + item.node : t("이 선로의 진단 선택"),
        ...pickAction(version, item.index, item.node)
    }, item.node ? h("span", { className: "ri-hit-center" }) : null);
}

function pinClass(nodes, index) {
    const node = nodes[index];
    const nearPrevious = nodes.slice(0, index).some(p => Math.abs(p.x - node.x) < 650 && Math.abs(p.y - node.y) < 360);
    const below = node.y < 600 || (nearPrevious && node.y < 9400);
    return "ri-pin-text " + (below ? "ri-pin-below" : "ri-pin-above") + (node.x > 9200 ? " ri-pin-left" : "");
}

function manualPin(targets, index, route, busy, t) {
    const node = targets[index];
    const options = (route.options || []).filter(n => n.id === node.id);
    const chosen = route.nodes || [];
    const at = chosen.findIndex(n => n.id === node.id);
    if (!options.length && at < 0) return null;
    const isChoice = options.length === 1;
    const label = isChoice ? t("+ 노드 #") : options.length ? t("패널에서 추가 #") :
        at === 0 ? t("고정 시작점 #") : at === chosen.length - 1 ? t("고정 끝점 #") : t("높이 조정 #");
    const action = {
        type: "button", disabled: busy, onMouseDown: stopMapEvent, onMouseUp: stopMapEvent,
        onClick(event) { event.stopPropagation(); extendGrade(route, options[0]); }
    };
    return h("div", { key: node.id, className: "ri-pin", style: { left: node.x / 100 + "%", top: node.y / 100 + "%" } },
        isChoice ? h("button", { ...action, className: "ri-route-hit", tabIndex: -1, "aria-label": label + node.id }, "+") :
            h("span", { className: "ri-pin-center" }),
        isChoice ? h("button", { ...action, className: pinClass(targets, index) + " ri-route-choice" }, label + node.id) :
            h("span", { className: pinClass(targets, index) + " ri-route-fixed" }, label + node.id));
}

function NodeLabels() {
    const t = useTranslator();
    const raw = useValue(labelsBinding);
    const hitsRaw = useValue(targetsBinding);
    const editRaw = useValue(editBinding);
    const manualRaw = useValue(manualBinding);
    const routeTargetsRaw = useValue(manualTargetsBinding);
    const busy = !!useValue(batchBinding);
    const nodes = useMemo(() => readBinding(raw, []), [raw]);
    const hits = useMemo(() => readBinding(hitsRaw, {}), [hitsRaw]);
    const hitItems = useMemo(() => Array.isArray(hits.items)
        ? hits.items.filter(item => item && Number.isInteger(item.index) && Number.isFinite(item.x) && Number.isFinite(item.y))
        : [], [hits]);
    const edit = useMemo(() => readBinding(editRaw, {}), [editRaw]);
    const manual = useMemo(() => readBinding(manualRaw, {}), [manualRaw]);
    const routeTargets = useMemo(() => readBinding(routeTargetsRaw, []), [routeTargetsRaw]);
    if (manual.version !== undefined)
        return h("div", { className: "ri-map-labels" }, routeTargets.map((_node, i) => manualPin(routeTargets, i, manual, busy, t)));
    if (!nodes.length && !hitItems.length) return null;
    return h("div", { className: "ri-map-labels" },
        hitItems.map((item, i) => mapTarget(item, i, hits.version, t)),
        nodes.map((node, i) => {
        // Keep the anchor on the node even when neighboring labels need opposite sides.
        return h("div", { key: node.id, className: "ri-pin", style: { left: node.x / 100 + "%", top: node.y / 100 + "%" } },
            h("span", { className: "ri-pin-center" }),
            h("button", { type: "button", className: pinClass(nodes, i),
                disabled: !edit.nodes || !edit.nodes.includes(node.id),
                ...pickAction(edit.version, edit.index, node.id) },
                t("노드 #") + node.id));
    }));
}

export default function register(registry) {
    registry.append("GameTopLeft", Inspector);
    registry.append("Game", NodeLabels);
}
export const hasCSS = true;
