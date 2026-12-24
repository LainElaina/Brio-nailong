"use strict";
const bridge = window.chrome.webview;
const post = data => bridge.postMessage(data.replace(/[\r\n]/g, " "));
let current = 0, loaded = false, busy = false, missing = 0, paused = false;
let opening = Promise.resolve();
let frozen = null, revision = 0;
const fail = error => post("error " + current + " " + String(error).slice(0, 220));
window.onerror = (_, url, line, col, error) => fail(error || _);
window.onunhandledrejection = e => fail(e.reason);

const files = {
    async load(path) {
        const key = path.toLowerCase().replaceAll("\\", "/");
        if (!/^[a-z0-9_./~-]+\.(avfx|atex|tex)$/.test(key) || key.includes("..")) return null;
        const response = await fetch("/game/" + key);
        return response.ok ? new Uint8Array(await response.arrayBuffer()) : null;
    }
};
const player = AvfxPlayer.create(document.querySelector("canvas"), {files});
player.stage.setFrameCap(30);
player.stage.renderer.setPixelRatio(Math.min(devicePixelRatio, 2));
player.setView({background:"#171a24", floor:false, grid:true, worldAxes:false, loop:true, loopDelay:0});
player.on(e => {
    if (e.type === "missing") missing++;
    if (e.type === "error" && loaded) fail(e.message);
});
function view(angle, radius, distance, mannequins) {
    const theta = angle * Math.PI / 180;
    player.setStage({showCaster:!!mannequins, showTarget:!!mannequins, distance, face:true});
    player.setCamera({position:[radius*Math.cos(theta), 1+radius*0.33, distance/2+radius*Math.sin(theta)],
                      target:[0,1,distance/2], fov:45});
}
view(-15, 7, 3, 1);
bridge.addEventListener("message", async ({data}) => {
    const [op, id, path, ...args] = data.split(" ");
    if (op !== "frame") { frozen = null; revision++; }
    if (op === "open") {
        loaded = false;
        current = id;
        paused = false;
        // Player.open mutates shared renderer state. Serialize opens, dropping
        // superseded requests even if the previous AVFX is still fetching textures.
        opening = opening.then(async () => {
            if (current !== id) return;
            missing = 0;
            const bytes = await files.load(path);
            if (current !== id) return;
            if (!bytes) return fail("本机游戏中没有此 AVFX");
            await player.open(bytes, path);
            if (current !== id) return;
            loaded = true;
            if (paused) player.pause(); else player.play();
            post("loaded " + id + " " + missing);
        }).catch(error => { if (current === id) fail(error); });
    } else if (op === "view") view(...[id,path,...args].map(Number));
    else if (op === "pause") { paused = true; player.pause(); }
    else if (op === "play") { paused = false; player.play(); }
    else if (op === "restart") { paused = false; player.restart(); player.play(); }
    else if (op === "frame" && loaded && id === current && !busy) {
        busy = true;
        try {
            const before = revision;
            const image = frozen ?? await player.snapshot(320);
            if (paused && revision === before) frozen = image;
            if (current === id) post("frame " + id + " " + image.split(",")[1]);
        } finally { busy = false; }
    }
});
post("ready");
