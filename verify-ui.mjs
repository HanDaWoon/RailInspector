import assert from "node:assert/strict";

const values = new Map();
const state = new Map();
const triggers = [];
let hook = 0;
globalThis.window = {
    React: {
        createElement: (type, props, ...children) => ({ type, props, children }),
        useState(initial) {
            const id = hook++;
            if (!state.has(id)) state.set(id, initial);
            return [state.get(id), value => state.set(id, value)];
        },
        useRef: current => ({ current }),
        useMemo: calculate => calculate(),
        useEffect() {}
    },
    "cs2/api": {
        bindValue: (_group, key, initial) => ({ key, initial }),
        useValue: binding => values.get(binding.key) ?? binding.initial,
        trigger: (...args) => triggers.push(args)
    },
    "cs2/ui": { FloatingButton: "FloatingButton", Tooltip: "Tooltip" }
};

const { default: register } = await import("./dist/RailInspector/RailInspector.mjs");
const panels = new Map();
register({ append: (slot, panel) => panels.set(slot, panel) });

function render(slot) {
    hook = 0;
    return panels.get(slot)();
}

function* descendants(node) {
    if (!node || typeof node !== "object" || !node.children) return;
    yield node;
    for (const child of node.children.flat()) yield* descendants(child);
}

function button(tree, label) {
    const element = [...descendants(tree)].find(node =>
        node.props?.["aria-label"] === label || (node.type === "button" && node.children.includes(label)));
    assert.ok(element, `Missing button: ${label}`);
    return element;
}

values.set("report", JSON.stringify({ generation: 7, count: 2, items: [
    { kind: "급경사", rail: "기차", review: true },
    { kind: "경사 급변", rail: "트램", review: true }
] }));
button(render("GameTopLeft"), "Rail Operations").props.onSelect();
const english = render("GameTopLeft");
button(english, "Train").props.onClick();
const trainOnly = render("GameTopLeft");
assert.equal(button(trainOnly, "Train").props["aria-pressed"], true);
const findings = [...descendants(trainOnly)].filter(node => node.props?.className === "ri-row");
assert.equal(findings.length, 1);
assert.match(JSON.stringify(findings[0]), /Steep grade/);
findings[0].props.onClick();
assert.deepEqual(triggers.at(-1), ["RailInspector", "locate", 7, 0]);

values.set("korean", true);
const korean = render("GameTopLeft");
assert.equal(button(korean, "기차").props["aria-pressed"], true);
assert.ok([...descendants(korean)].some(node => node.children.includes("급경사")));
button(korean, "선로·운행 관리");

values.set("report", '{"items":null}');
values.set("speedOverrides", "{}");
values.set("nodeLabels", "[");
assert.doesNotThrow(() => render("GameTopLeft"));
assert.equal(render("Game"), null);
values.set("report", "{");
assert.doesNotThrow(() => render("GameTopLeft"));

values.set("report", JSON.stringify({ generation: 7, count: 2, items: [
    null,
    { kind: "급경사", rail: "기차", review: true }
] }));
values.set("preview", JSON.stringify({ version: 7, index: 0, enabled: true }));
const partialReport = render("GameTopLeft");
const validRows = [...descendants(partialReport)].filter(node => node.props?.className === "ri-row");
assert.equal(validRows.length, 1);
validRows[0].props.onClick();
assert.deepEqual(triggers.at(-1), ["RailInspector", "locate", 7, 1]);
values.set("report", '{"generation":8,"items":[null]}');
assert.doesNotThrow(() => render("GameTopLeft"));
values.set("hitTargets", '{"version":8,"items":"not a list"}');
assert.equal(render("Game"), null);
values.set("hitTargets", '{"version":8,"items":[null,{}]}');
assert.equal(render("Game"), null);

console.log("Passed English fallback, Korean switching, stable filter and action keys, and broken binding checks.");
