import readline from "node:readline";
import vm from "node:vm";
import util from "node:util";

const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });

let rpcSeq = 1;
const pendingRpc = new Map();

function sendMsg(obj) {
  process.stdout.write(JSON.stringify(obj) + "\n");
}

function callHostJson(method, argsJson) {
  let args = {};
  if (typeof argsJson === "string" && argsJson.length > 0) {
    try {
      args = JSON.parse(argsJson);
    } catch {
      args = {};
    }
  }
  return new Promise((resolve, reject) => {
    const reqId = rpcSeq++;
    pendingRpc.set(reqId, { resolve, reject });
    sendMsg({ type: "rpc", reqId, method, args });
  });
}

function formatVal(v) {
  if (typeof v === "string") return v;
  try {
    return JSON.stringify(v, null, 2);
  } catch {
    return util.inspect(v, { depth: 4, colors: false });
  }
}

function writeRaw(text) {
  sendMsg({ type: "write", text: String(text) });
}

function emitImagePath(pathStr) {
  if (typeof pathStr === "string" && pathStr.length > 0) {
    sendMsg({ type: "emit_image", path: pathStr });
  }
}

const hostBridge = {
  callHostJson,
  writeRaw,
  formatVal,
  emitImagePath,
  setTimeout: (fn, ms, ...args) => setTimeout(fn, ms, ...args),
  clearTimeout: (id) => clearTimeout(id),
  allowFetch: process.env.COMPUTER_JS_ALLOW_FETCH === "1",
  fetch: process.env.COMPUTER_JS_ALLOW_FETCH === "1" ? globalThis.fetch : undefined,
};

const sandbox = Object.create(null);
sandbox.__hostInit = hostBridge;

const vmContext = vm.createContext(sandbox, {
  name: "computer_js",
  codeGeneration: {
    strings: false,
    wasm: false,
  },
});

const bootstrapScript = new vm.Script(`'use strict';
(() => {
  const _h = globalThis.__hostInit;
  delete globalThis.__hostInit;

  const formatArgs = (args) => args.map((v) => _h.formatVal(v)).join(" ");
  const writeOut = (...args) => _h.writeRaw(formatArgs(args));

  const emitImage = (target) => {
    if (!target) return;
    if (typeof target === "string") {
      _h.emitImagePath(target);
      return;
    }
    if (typeof target === "object") {
      if (typeof target.path === "string") {
        _h.emitImagePath(target.path);
        return;
      }
      if (target.screenshot && typeof target.screenshot.path === "string") {
        _h.emitImagePath(target.screenshot.path);
        return;
      }
      if (Array.isArray(target.screenshots)) {
        for (const s of target.screenshots) {
          if (s && typeof s.path === "string") {
            _h.emitImagePath(s.path);
          }
        }
      }
    }
  };

  const normalizeWindowArg = (input) => {
    if (input == null) return {};
    if (typeof input === "number") return { window_id: input };
    if (typeof input === "object") {
      const out = { ...input };
      if (out.window && typeof out.window === "object" && out.window.id != null && out.window_id == null) {
        out.window_id = out.window.id;
      }
      if (out.id != null && out.window_id == null && out.app == null) {
        out.window_id = out.id;
      }
      if (out.screenshotId != null && out.screenshot_id == null) {
        out.screenshot_id = out.screenshotId;
      }
      if (out.scrollX != null && out.scroll_x == null) out.scroll_x = out.scrollX;
      if (out.scrollY != null && out.scroll_y == null) out.scroll_y = out.scrollY;
      if (out.mouse_button != null && out.button == null) out.button = out.mouse_button;
      return out;
    }
    return {};
  };

  const callHost = async (method, args = {}) => {
    const jsonRes = await _h.callHostJson(String(method), JSON.stringify(args || {}));
    return jsonRes === undefined || jsonRes === null || jsonRes === "" ? null : JSON.parse(jsonRes);
  };

  const sky = Object.freeze({
    target: "windows",
    list_apps: (opts = {}) => callHost("list_apps", opts),
    launch_app: (opts) => callHost("launch_app", typeof opts === "string" ? { app: opts } : (opts || {})),
    list_windows: (opts = {}) => callHost("list_windows", opts),
    get_window: (input) => callHost("get_window", normalizeWindowArg(input)),
    activate_window: (input) => callHost("activate_window", normalizeWindowArg(input)),

    async get_window_state(opts = {}) {
      const norm = normalizeWindowArg(opts);
      const shouldEmit = norm.emit !== false;
      delete norm.emit;
      const res = await callHost("get_window_state", norm);
      if (shouldEmit && res && Array.isArray(res.screenshots)) {
        emitImage(res);
      }
      return res;
    },

    async inspect_region(opts = {}) {
      const norm = normalizeWindowArg(opts);
      const shouldEmit = norm.emit !== false;
      delete norm.emit;
      const res = await callHost("inspect_region", norm);
      if (shouldEmit && res && res.screenshot) {
        emitImage(res.screenshot);
      }
      return res;
    },

    click: (opts) => callHost("click", normalizeWindowArg(opts)),
    set_value: (opts) => callHost("set_value", normalizeWindowArg(opts)),
    type_text: (opts) => callHost("type_text", normalizeWindowArg(opts)),
    press_key: (opts) => callHost("press_key", normalizeWindowArg(opts)),
    hold_key: (opts) => callHost("hold_key", normalizeWindowArg(opts)),
    mouse_relative: (opts) => callHost("mouse_relative", normalizeWindowArg(opts)),
    scroll: (opts) => callHost("scroll", normalizeWindowArg(opts)),
    drag: (opts) => callHost("drag", normalizeWindowArg(opts)),
    secondary_action: (opts) => callHost("secondary_action", normalizeWindowArg(opts)),
    perform_secondary_action: (opts) => callHost("secondary_action", normalizeWindowArg(opts)),
    sequence: (opts) => callHost("sequence", normalizeWindowArg(opts)),

    async screenshot(opts = {}) {
      const shouldEmit = opts.emit !== false;
      const clean = { ...opts };
      delete clean.emit;
      const res = await callHost("screenshot", clean);
      if (shouldEmit && res && res.screenshot) {
        emitImage(res.screenshot);
      }
      return res;
    },

    wait: (opts) => callHost("wait", typeof opts === "number" ? { ms: opts } : (opts || {})),
  });

  const sleep = (ms) => new Promise((r) => _h.setTimeout(r, Math.max(0, Math.min(30000, Number(ms) || 0))));

  globalThis.sky = sky;
  globalThis.write = writeOut;
  globalThis.emitImage = emitImage;
  globalThis.sleep = sleep;
  globalThis.nodeRepl = Object.freeze({ write: writeOut, emitImage });
  globalThis.console = Object.freeze({
    log: writeOut,
    info: writeOut,
    warn: (...a) => writeOut("[warn]", ...a),
    error: (...a) => writeOut("[error]", ...a),
  });
  globalThis.setTimeout = (fn, ms, ...args) => _h.setTimeout(fn, ms, ...args);
  globalThis.clearTimeout = (id) => _h.clearTimeout(id);
  if (_h.allowFetch && typeof _h.fetch === "function") {
    globalThis.fetch = _h.fetch;
  }
})();
`);
bootstrapScript.runInContext(vmContext);

async function handleEval(id, code) {
  try {
    const wrapped = `'use strict';\n(async () => {\n${code}\n})()`;
    const script = new vm.Script(wrapped, { filename: `computer_js_cell_${id}.mjs` });
    const val = await script.runInContext(vmContext);
    sendMsg({
      type: "eval_result",
      id,
      ok: true,
      value: val === undefined ? null : formatVal(val),
    });
  } catch (err) {
    const message = err && err.stack ? String(err.stack) : String(err);
    sendMsg({ type: "eval_result", id, ok: false, error: message });
  }
}

rl.on("line", (line) => {
  if (!line || !line.trim()) return;
  let msg;
  try {
    msg = JSON.parse(line);
  } catch {
    return;
  }

  if (msg.type === "rpc_result") {
    const entry = pendingRpc.get(msg.reqId);
    if (entry) {
      pendingRpc.delete(msg.reqId);
      if (msg.ok) {
        const serialized = msg.result === undefined ? "null" : JSON.stringify(msg.result);
        entry.resolve(serialized);
      } else {
        entry.reject(new Error(msg.error || "RPC call failed"));
      }
    }
  } else if (msg.type === "eval") {
    handleEval(msg.id, msg.code || "");
  }
});

sendMsg({ type: "ready" });
