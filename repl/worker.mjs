import crypto from "node:crypto";
import dns from "node:dns/promises";
import net from "node:net";
import readline from "node:readline";
import vm from "node:vm";

const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });

const ALLOW_FETCH = process.env.COMPUTER_JS_ALLOW_FETCH === "1";
const ALLOW_PRIVATE_FETCH = process.env.COMPUTER_JS_ALLOW_PRIVATE_FETCH === "1";
const MAX_FETCH_BODY_BYTES = 10 * 1024 * 1024;
const MAX_FETCH_BODY_CHARS = 10 * 1024 * 1024;
const MAX_FETCH_REDIRECTS = 5;
const MAX_EVAL_WRITE_BYTES = 512 * 1024;
const MAX_ACTIVE_TIMERS = 256;
const MAX_TIMER_MS = 2147483647;
const MAX_STDERR_ERROR_CHARS = 2000;

// Capture pristine host intrinsics so host IPC serialization stays isolated.
const hostJsonStringify = JSON.stringify;
const hostJsonParse = JSON.parse;
const hostObjectCreate = Object.create;
const hostObjectAssign = Object.assign;
const hostObjectEntries = Object.entries;
const hostArrayIsArray = Array.isArray;
const hostNumberIsFinite = Number.isFinite;
const hostMathMax = Math.max;
const hostMathMin = Math.min;
const hostMathFloor = Math.floor;

const hostTimers = new Map();
const hostTimerOwners = new Map();
const hostRpcOwners = new Map();
const abortedEvalIds = new Set();
let activeEvalId = null;
let evalWriteBytes = 0;
let evalWriteLimitWarned = false;
let stdinClosed = false;
let vmBridge = null;

function makeFrame(props) {
  return hostObjectAssign(hostObjectCreate(null), props);
}

function sendMsg(obj) {
  try {
    process.stdout.write(hostJsonStringify(obj) + "\n");
  } catch {
    // Broken pipe or closed stdout; exit cleanly on next close event.
  }
}

function exitCleanly() {
  for (const handle of hostTimers.values()) {
    clearTimeout(handle);
  }
  hostTimers.clear();
  hostTimerOwners.clear();
  hostRpcOwners.clear();
  process.exit(0);
}

function sanitizeHostStackText(text) {
  if (typeof text !== "string" || text.length === 0) return "";
  const lines = text.split("\n");
  const kept = [];
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i];
    if (
      line.includes("worker.mjs") ||
      line.includes("file:///") ||
      line.includes("node:internal") ||
      line.includes("node:readline") ||
      line.includes("node:events")
    ) {
      continue;
    }
    kept.push(line);
  }
  return kept.length > 0 ? kept.join("\n") : lines[0];
}

function safeHostErrorString(err) {
  // Never pass host-realm Error instances into the VM formatter.
  if (err instanceof Error) {
    const raw =
      typeof err.stack === "string" && err.stack.length > 0
        ? err.stack
        : `${err.name || "Error"}: ${err.message || ""}`;
    return sanitizeHostStackText(raw);
  }
  if (vmBridge && typeof vmBridge.formatError === "function") {
    try {
      const formatted = vmBridge.formatError(err);
      if (typeof formatted === "string" && formatted.length > 0) {
        return formatted;
      }
    } catch {
      // Fall back to primitive host string conversion below.
    }
  }
  try {
    return String(err);
  } catch {
    return "Unknown error";
  }
}

function reportBackgroundError(kind, errorText, originEvalId) {
  try {
    const safeKind = typeof kind === "string" && kind.length > 0 ? kind : "Error";
    const safeText = typeof errorText === "string" && errorText.length > 0 ? errorText : "Unknown error";
    const isForeignOrigin = originEvalId !== undefined && originEvalId !== activeEvalId;
    if (!isForeignOrigin && activeEvalId !== null) {
      const id = activeEvalId;
      activeEvalId = null;
      abortedEvalIds.add(id);
      sendMsg(makeFrame({ type: "eval_result", id, ok: false, fatal: true, error: `${safeKind}: ${safeText}` }));
      return;
    }
    const truncated =
      safeText.length > MAX_STDERR_ERROR_CHARS
        ? safeText.slice(0, MAX_STDERR_ERROR_CHARS) + "..."
        : safeText;
    try {
      process.stderr.write(`[${safeKind}] ${truncated}\n`);
    } catch {
      // Ignore stderr write errors.
    }
  } catch {
    // Never allow any host-realm exception to propagate into the VM.
  }
}

function reportEvalResult(id, ok, isUndefined, formattedValue, errorText, errorCode, errorOperation, errorOutcome) {
  try {
    if (typeof id !== "number" && typeof id !== "string") return;
    if (activeEvalId !== id) return;
    activeEvalId = null;

    const isOk = ok === true;
    const isUndef = isUndefined === true;
    if (isOk) {
      const valStr = typeof formattedValue === "string" ? formattedValue : "";
      sendMsg(
        makeFrame({
          type: "eval_result",
          id,
          ok: true,
          value: isUndef ? null : valStr,
        })
      );
    } else {
      const errStr = typeof errorText === "string" && errorText.length > 0 ? errorText : "JS execution failed";
      const frame = makeFrame({
        type: "eval_result",
        id,
        ok: false,
        error: errStr,
      });
      if (typeof errorCode === "string" && errorCode.length > 0) frame.errorCode = errorCode;
      if (typeof errorOperation === "string" && errorOperation.length > 0) frame.errorOperation = errorOperation;
      if (typeof errorOutcome === "string" && errorOutcome.length > 0) frame.errorOutcome = errorOutcome;
      sendMsg(frame);
    }
    if (stdinClosed) {
      exitCleanly();
    }
  } catch {
    // Never allow any host-realm exception to propagate into the VM.
  }
}

function writeRaw(text) {
  try {
    if (typeof text !== "string") return;
    if (evalWriteBytes >= MAX_EVAL_WRITE_BYTES) {
      if (!evalWriteLimitWarned) {
        evalWriteLimitWarned = true;
        sendMsg(
          makeFrame({
            type: "write",
            text: `[output truncated: exceeded ${MAX_EVAL_WRITE_BYTES} bytes per cell]`,
          })
        );
      }
      return;
    }
    const byteLen = Buffer.byteLength(text, "utf8");
    const remaining = MAX_EVAL_WRITE_BYTES - evalWriteBytes;
    if (byteLen <= remaining) {
      evalWriteBytes += byteLen;
      sendMsg(makeFrame({ type: "write", text }));
    } else {
      evalWriteBytes = MAX_EVAL_WRITE_BYTES;
      const clipped = text.slice(0, hostMathMax(0, remaining));
      if (clipped.length > 0) {
        sendMsg(makeFrame({ type: "write", text: clipped }));
      }
      if (!evalWriteLimitWarned) {
        evalWriteLimitWarned = true;
        sendMsg(
          makeFrame({
            type: "write",
            text: `[output truncated: exceeded ${MAX_EVAL_WRITE_BYTES} bytes per cell]`,
          })
        );
      }
    }
  } catch {
    // Never allow any host-realm exception to propagate into the VM.
  }
}

function emitImageHost(pathStr, screenshotIdStr) {
  try {
    const msg = hostObjectCreate(null);
    msg.type = "emit_image";
    if (typeof pathStr === "string" && pathStr.length > 0) {
      msg.path = pathStr;
    }
    if (typeof screenshotIdStr === "string" && screenshotIdStr.length > 0) {
      msg.screenshot_id = screenshotIdStr;
    }
    if (msg.path !== undefined || msg.screenshot_id !== undefined) {
      sendMsg(msg);
    }
  } catch {
    // Never allow any host-realm exception to propagate into the VM.
  }
}

function sendRpcHost(reqId, method, argsJson) {
  try {
    if (typeof reqId !== "number" || !hostNumberIsFinite(reqId)) return;
    if (typeof method !== "string" || method.length === 0) return;
    let args = {};
    if (typeof argsJson === "string" && argsJson.length > 0) {
      try {
        args = hostJsonParse(argsJson);
      } catch {
        args = {};
      }
    }
    hostRpcOwners.set(reqId, activeEvalId);
    sendMsg(makeFrame({ type: "rpc", reqId, method, args }));
  } catch {
    // Never allow any host-realm exception to propagate into the VM.
  }
}

function scheduleTimerHost(id, ms) {
  try {
    if (typeof id !== "number" || !hostNumberIsFinite(id)) return;
    const rawMs = typeof ms === "number" && hostNumberIsFinite(ms) ? hostMathFloor(ms) : 0;
    const clampedMs = hostMathMax(0, hostMathMin(MAX_TIMER_MS, rawMs));
    const existing = hostTimers.get(id);
    if (existing !== undefined) {
      clearTimeout(existing);
    }
    const ownerEvalId = activeEvalId;
    hostTimerOwners.set(id, ownerEvalId);
    const handle = setTimeout(() => {
      hostTimers.delete(id);
      const timerOwner = hostTimerOwners.get(id);
      hostTimerOwners.delete(id);
      if (vmBridge && typeof vmBridge.fireTimer === "function") {
        try {
          vmBridge.fireTimer(id, timerOwner);
        } catch (err) {
          reportBackgroundError("uncaughtException", safeHostErrorString(err), timerOwner);
        }
      }
    }, clampedMs);
    hostTimers.set(id, handle);
  } catch {
    // Never allow any host-realm exception to propagate into the VM.
  }
}

function cancelTimerHost(id) {
  try {
    if (typeof id !== "number" || !hostNumberIsFinite(id)) return;
    hostTimerOwners.delete(id);
    const handle = hostTimers.get(id);
    if (handle !== undefined) {
      hostTimers.delete(id);
      clearTimeout(handle);
    }
  } catch {
    // Never allow any host-realm exception to propagate into the VM.
  }
}

function isPrivateOrReservedIpv4(ip) {
  const parts = ip.split(".");
  if (parts.length !== 4) return true;
  const nums = parts.map((p) => Number(p));
  if (nums.some((n) => !Number.isInteger(n) || n < 0 || n > 255)) return true;
  const [a, b, c] = nums;
  if (a === 0) return true; // 0.0.0.0/8
  if (a === 10) return true; // 10.0.0.0/8
  if (a === 100 && b >= 64 && b <= 127) return true; // 100.64.0.0/10 (CGNAT)
  if (a === 127) return true; // 127.0.0.0/8 (loopback)
  if (a === 169 && b === 254) return true; // 169.254.0.0/16 (link-local & cloud metadata)
  if (a === 172 && b >= 16 && b <= 31) return true; // 172.16.0.0/12
  if (a === 192 && b === 0 && c === 0) return true; // 192.0.0.0/24
  if (a === 192 && b === 0 && c === 2) return true; // 192.0.2.0/24
  if (a === 192 && b === 168) return true; // 192.168.0.0/16
  if (a === 198 && (b === 18 || b === 19)) return true; // 198.18.0.0/15
  if (a >= 224) return true; // multicast & reserved (224.0.0.0/4, 240.0.0.0/4)
  return false;
}

function parseIpv6Hextets(ip) {
  let addr = ip;
  // Convert trailing embedded IPv4 (e.g. ::ffff:127.0.0.1 or 0:0:0:0:0:ffff:127.0.0.1) to 2 hextets
  const lastColon = addr.lastIndexOf(":");
  if (lastColon !== -1 && addr.slice(lastColon + 1).includes(".")) {
    const v4Part = addr.slice(lastColon + 1);
    if (net.isIP(v4Part) !== 4) return null;
    const octets = v4Part.split(".").map((n) => Number(n));
    const hi = ((octets[0] << 8) | octets[1]).toString(16);
    const lo = ((octets[2] << 8) | octets[3]).toString(16);
    addr = addr.slice(0, lastColon + 1) + hi + ":" + lo;
  }

  const dblIdx = addr.indexOf("::");
  let groups;
  if (dblIdx !== -1) {
    if (addr.indexOf("::", dblIdx + 2) !== -1) return null;
    const left = dblIdx === 0 ? [] : addr.slice(0, dblIdx).split(":");
    const right = dblIdx + 2 === addr.length ? [] : addr.slice(dblIdx + 2).split(":");
    const missing = 8 - (left.length + right.length);
    if (missing < 1) return null;
    groups = [...left, ...new Array(missing).fill("0"), ...right];
  } else {
    groups = addr.split(":");
    if (groups.length !== 8) return null;
  }

  const out = new Array(8);
  for (let i = 0; i < 8; i++) {
    if (!/^[0-9a-f]{1,4}$/i.test(groups[i])) return null;
    out[i] = parseInt(groups[i], 16);
  }
  return out;
}

function isPrivateOrReservedIp(rawIp) {
  if (typeof rawIp !== "string" || rawIp.length === 0) return true;
  const ip = rawIp.trim().toLowerCase().split("%")[0];
  const ver = net.isIP(ip);
  if (ver === 4) return isPrivateOrReservedIpv4(ip);
  if (ver !== 6) return true;

  const h = parseIpv6Hextets(ip);
  if (!h) return true;

  const allZero0to5 = h[0] === 0 && h[1] === 0 && h[2] === 0 && h[3] === 0 && h[4] === 0 && h[5] === 0;
  // Unspecified :: and loopback ::1
  if (allZero0to5 && h[6] === 0 && (h[7] === 0 || h[7] === 1)) return true;

  const hextetsToIpv4 = (hi, lo) =>
    `${(hi >> 8) & 0xff}.${hi & 0xff}.${(lo >> 8) & 0xff}.${lo & 0xff}`;

  // IPv4-mapped ::ffff:0:0/96 or deprecated IPv4-compatible ::/96
  if (h[0] === 0 && h[1] === 0 && h[2] === 0 && h[3] === 0 && h[4] === 0 && (h[5] === 0xffff || h[5] === 0)) {
    return isPrivateOrReservedIpv4(hextetsToIpv4(h[6], h[7]));
  }
  // SIIT ::ffff:0:0:0/96
  if (h[0] === 0 && h[1] === 0 && h[2] === 0 && h[3] === 0 && h[4] === 0xffff && h[5] === 0) {
    return isPrivateOrReservedIpv4(hextetsToIpv4(h[6], h[7]));
  }
  // NAT64 well-known 64:ff9b::/96 and local-use 64:ff9b:1::/48
  if (h[0] === 0x0064 && h[1] === 0xff9b && ((h[2] === 0 && h[3] === 0 && h[4] === 0 && h[5] === 0) || h[2] === 1)) {
    return true;
  }
  // Discard-Only 100::/64
  if (h[0] === 0x0100 && h[1] === 0 && h[2] === 0 && h[3] === 0) return true;
  // Documentation 2001:db8::/32
  if (h[0] === 0x2001 && h[1] === 0x0db8) return true;
  // ULA fc00::/7
  if ((h[0] & 0xfe00) === 0xfc00) return true;
  // Link-local fe80::/10
  if ((h[0] & 0xffc0) === 0xfe80) return true;
  // Multicast ff00::/8
  if ((h[0] & 0xff00) === 0xff00) return true;

  return false;
}

async function assertFetchUrlAllowed(urlObj) {
  if (urlObj.protocol !== "http:" && urlObj.protocol !== "https:") {
    throw new Error(`Unsupported URL protocol '${urlObj.protocol}'. Only http: and https: are allowed.`);
  }
  if (ALLOW_PRIVATE_FETCH) return;

  let host = String(urlObj.hostname || "").trim().toLowerCase();
  if (host.startsWith("[") && host.endsWith("]")) {
    host = host.slice(1, -1);
  }
  host = host.replace(/\.+$/, "");
  if (!host) {
    throw new Error("Invalid URL: missing hostname.");
  }

  if (
    host === "localhost" ||
    host.endsWith(".localhost") ||
    host.endsWith(".local") ||
    host.endsWith(".internal")
  ) {
    throw new Error(
      `Blocked fetch to private/loopback host '${host}'. Set COMPUTER_JS_ALLOW_PRIVATE_FETCH=1 to opt in.`
    );
  }

  if (net.isIP(host) !== 0) {
    if (isPrivateOrReservedIp(host)) {
      throw new Error(
        `Blocked fetch to private/reserved IP '${host}'. Set COMPUTER_JS_ALLOW_PRIVATE_FETCH=1 to opt in.`
      );
    }
    return;
  }

  let addrs;
  try {
    addrs = await dns.lookup(host, { all: true, verbatim: true });
  } catch (err) {
    throw new Error(`DNS lookup failed for '${host}': ${err && err.message ? err.message : String(err)}`);
  }

  if (!hostArrayIsArray(addrs) || addrs.length === 0) {
    throw new Error(`DNS lookup returned no addresses for '${host}'.`);
  }

  for (const entry of addrs) {
    if (isPrivateOrReservedIp(entry.address)) {
      throw new Error(
        `Blocked fetch to '${host}' resolving to private/reserved IP '${entry.address}'. Set COMPUTER_JS_ALLOW_PRIVATE_FETCH=1 to opt in.`
      );
    }
  }
}

async function readResponseTextBounded(res, maxBytes) {
  const contentLenRaw = res.headers && typeof res.headers.get === "function" ? res.headers.get("content-length") : null;
  if (contentLenRaw !== null) {
    const declared = Number(contentLenRaw);
    if (hostNumberIsFinite(declared) && declared > maxBytes) {
      try {
        if (res.body && typeof res.body.cancel === "function") await res.body.cancel();
      } catch {}
      throw new Error(`Fetch response exceeded maximum allowed size (${maxBytes} bytes).`);
    }
  }

  if (!res.body || typeof res.body.getReader !== "function") {
    const txt = await res.text();
    if (Buffer.byteLength(txt, "utf8") > maxBytes) {
      throw new Error(`Fetch response exceeded maximum allowed size (${maxBytes} bytes).`);
    }
    return txt;
  }

  const reader = res.body.getReader();
  const chunks = [];
  let totalBytes = 0;
  try {
    while (true) {
      const { done, value } = await reader.read();
      if (done) break;
      if (value) {
        totalBytes += value.byteLength;
        if (totalBytes > maxBytes) {
          try {
            await reader.cancel();
          } catch {}
          throw new Error(`Fetch response exceeded maximum allowed size (${maxBytes} bytes).`);
        }
        chunks.push(Buffer.from(value.buffer, value.byteOffset, value.byteLength));
      }
    }
  } finally {
    try {
      reader.releaseLock();
    } catch {}
  }

  return Buffer.concat(chunks, totalBytes).toString("utf8");
}

function sendFetchHost(fetchId, urlStr, initJson) {
  try {
    if (typeof fetchId !== "number" || !hostNumberIsFinite(fetchId)) return;
    const id = fetchId;
    const deliver = (ok, payload) => {
      if (vmBridge && typeof vmBridge.deliverFetch === "function") {
        try {
          const safePayload = typeof payload === "string" ? payload : "fetch failed";
          vmBridge.deliverFetch(id, ok === true, safePayload);
        } catch (err) {
          reportBackgroundError("unhandledRejection", safeHostErrorString(err));
        }
      }
    };

    if (!ALLOW_FETCH || typeof globalThis.fetch !== "function") {
      deliver(false, "fetch is disabled in computer_js.");
      return;
    }

    if (typeof urlStr !== "string" || urlStr.length === 0) {
      deliver(false, "Invalid URL: URL must be a non-empty string.");
      return;
    }

    let parsedUrl;
    try {
      parsedUrl = new URL(urlStr);
    } catch {
      deliver(false, `Invalid URL: ${urlStr}`);
      return;
    }

    if (parsedUrl.protocol !== "http:" && parsedUrl.protocol !== "https:") {
      deliver(false, `Unsupported URL protocol '${parsedUrl.protocol}'. Only http: and https: are allowed.`);
      return;
    }

    let rawInit = {};
    if (typeof initJson === "string" && initJson.length > 0) {
      try {
        const parsed = hostJsonParse(initJson);
        if (parsed && typeof parsed === "object" && !hostArrayIsArray(parsed)) {
          rawInit = parsed;
        }
      } catch {
        deliver(false, "Invalid fetch options.");
        return;
      }
    }

    const safeInit = {
      method: typeof rawInit.method === "string" ? rawInit.method : "GET",
      signal: AbortSignal.timeout(30000),
    };

    if (rawInit.headers && typeof rawInit.headers === "object" && !hostArrayIsArray(rawInit.headers)) {
      const cleanHeaders = hostObjectCreate(null);
      for (const [k, v] of hostObjectEntries(rawInit.headers)) {
        if (typeof k === "string" && typeof v === "string") {
          cleanHeaders[k] = v;
        }
      }
      safeInit.headers = cleanHeaders;
    }

    if (typeof rawInit.body === "string") {
      safeInit.body = rawInit.body;
    }

    Promise.resolve()
      .then(async () => {
        let currentUrl = parsedUrl;
        let currentMethod = safeInit.method;
        let currentHeaders = safeInit.headers ? hostObjectAssign(hostObjectCreate(null), safeInit.headers) : undefined;
        let currentBody = safeInit.body;
        let res = null;

        for (let hop = 0; hop <= MAX_FETCH_REDIRECTS; hop++) {
          await assertFetchUrlAllowed(currentUrl);
          const hopInit = {
            method: currentMethod,
            signal: safeInit.signal,
            redirect: "manual",
          };
          if (currentHeaders) hopInit.headers = currentHeaders;
          if (currentBody !== undefined) hopInit.body = currentBody;

          res = await globalThis.fetch(currentUrl.href, hopInit);
          const status = Number(res.status);
          const isRedirect = status === 301 || status === 302 || status === 303 || status === 307 || status === 308;
          if (!isRedirect) break;

          const loc = res.headers && typeof res.headers.get === "function" ? res.headers.get("location") : null;
          if (!loc) break;
          if (hop === MAX_FETCH_REDIRECTS) {
            throw new Error(`Fetch exceeded maximum redirect limit (${MAX_FETCH_REDIRECTS}).`);
          }

          try {
            if (res.body && typeof res.body.cancel === "function") await res.body.cancel();
          } catch {}

          const nextUrl = new URL(loc, currentUrl);
          if (nextUrl.origin !== currentUrl.origin && currentHeaders) {
            const filtered = hostObjectCreate(null);
            for (const [k, v] of hostObjectEntries(currentHeaders)) {
              const lk = k.toLowerCase();
              if (lk !== "authorization" && lk !== "cookie") {
                filtered[k] = v;
              }
            }
            currentHeaders = filtered;
          }
          if (status === 303 || ((status === 301 || status === 302) && currentMethod.toUpperCase() === "POST")) {
            currentMethod = "GET";
            currentBody = undefined;
          }
          currentUrl = nextUrl;
        }

        const bodyText = await readResponseTextBounded(res, MAX_FETCH_BODY_BYTES);
        if (bodyText.length > MAX_FETCH_BODY_CHARS) {
          throw new Error(`Fetch response exceeded maximum allowed size (${MAX_FETCH_BODY_CHARS} chars).`);
        }
        const headers = [];
        for (const [k, v] of res.headers.entries()) {
          headers.push([String(k), String(v)]);
        }
        const payload = hostJsonStringify(
          makeFrame({
            ok: Boolean(res.ok),
            status: Number(res.status),
            statusText: String(res.statusText || ""),
            url: String(res.url || currentUrl.href),
            headers,
            bodyText,
          })
        );
        deliver(true, payload);
      })
      .catch((err) => {
        let msg = "fetch failed";
        try {
          msg = err && typeof err.message === "string" ? err.message : String(err);
          if (err && err.cause) {
            const causeMsg = typeof err.cause.message === "string" ? err.cause.message : String(err.cause);
            if (causeMsg && !msg.includes(causeMsg)) {
              msg += `: ${causeMsg}`;
            }
          }
        } catch {
          msg = "fetch failed";
        }
        deliver(false, msg);
      });
  } catch {
    // Never allow any host-realm exception to propagate into the VM.
  }
}

const hostBridge = Object.freeze(
  hostObjectAssign(hostObjectCreate(null), {
    sendRpc: sendRpcHost,
    writeRaw,
    emitImage: emitImageHost,
    scheduleTimer: scheduleTimerHost,
    cancelTimer: cancelTimerHost,
    reportEvalResult,
    reportBackgroundError,
    allowFetch: ALLOW_FETCH,
    sendFetch: ALLOW_FETCH ? sendFetchHost : undefined,
  })
);

const sandbox = hostObjectCreate(null);
sandbox.__hostInit = hostBridge;

const vmContext = vm.createContext(sandbox, {
  name: "computer_js",
  codeGeneration: {
    strings: false,
    wasm: false,
  },
});

const bootstrapScript = new vm.Script(
  `'use strict';
(() => {
  const _h = globalThis.__hostInit;
  delete globalThis.__hostInit;

  // Capture pristine VM-realm primordials before any user code executes.
  // All bridge/formatting/runtime code below MUST invoke ONLY these captured
  // primordials via vmReflectApply so prototype poisoning in user code can never
  // hijack behavior or cause a cross-realm host exception.
  const VmError = Error;
  const VmTypeError = TypeError;
  const VmPromise = Promise;
  const VmMap = Map;
  const VmSet = Set;
  const VmNumber = Number;
  const VmString = String;
  const VmDate = Date;
  const VmRegExp = RegExp;

  const vmReflectApply = Reflect.apply;
  const vmPromiseThen = Promise.prototype.then;
  const vmFunctionHasInstance = Function.prototype[Symbol.hasInstance];

  const vmArrayIsArray = Array.isArray;
  const vmArrayJoin = Array.prototype.join;
  const vmArrayPush = Array.prototype.push;
  const vmArraySlice = Array.prototype.slice;

  const vmMapGet = Map.prototype.get;
  const vmMapSet = Map.prototype.set;
  const vmMapHas = Map.prototype.has;
  const vmMapDelete = Map.prototype.delete;
  const vmMapEntries = Map.prototype.entries;
  const vmMapKeys = Map.prototype.keys;
  const vmMapValues = Map.prototype.values;
  const vmMapForEach = Map.prototype.forEach;
  const vmMapSizeGetter = Object.getOwnPropertyDescriptor(Map.prototype, "size").get;

  const vmSetHas = Set.prototype.has;
  const vmSetAdd = Set.prototype.add;
  const vmSetDelete = Set.prototype.delete;
  const vmSetValues = Set.prototype.values;
  const vmSetForEach = Set.prototype.forEach;
  const vmSetSizeGetter = Object.getOwnPropertyDescriptor(Set.prototype, "size").get;

  const vmStringToLowerCase = String.prototype.toLowerCase;
  const vmStringTrim = String.prototype.trim;
  const vmStringSlice = String.prototype.slice;
  const vmStringSplit = String.prototype.split;
  const vmStringIndexOf = String.prototype.indexOf;

  const vmObjectCreate = Object.create;
  const vmObjectFreeze = Object.freeze;
  const vmObjectAssign = Object.assign;
  const vmObjectKeys = Object.keys;
  const vmObjectGetOwnPropertyNames = Object.getOwnPropertyNames;
  const vmObjectGetOwnPropertySymbols = Object.getOwnPropertySymbols;
  const vmObjectToString = Object.prototype.toString;

  const vmDateToISOString = Date.prototype.toISOString;
  const vmDateGetTime = Date.prototype.getTime;
  const vmSymbolToString = Symbol.prototype.toString;
  const vmRegExpToString = RegExp.prototype.toString;

  const vmJsonParse = JSON.parse;
  const vmJsonStringify = JSON.stringify;
  const vmNumberIsFinite = Number.isFinite;
  const vmMathMax = Math.max;
  const vmMathMin = Math.min;
  const vmMathFloor = Math.floor;

  // Keep references to own-property helpers live so lint/static checks see full primordial capture.
  void vmArraySlice;
  void vmStringTrim;
  void vmStringSlice;
  void vmObjectGetOwnPropertyNames;
  void vmObjectGetOwnPropertySymbols;
  void vmObjectToString;

  const resolvedPromise = (val) => new VmPromise((resolve) => resolve(val));
  const rejectedPromise = (err) => new VmPromise((_, reject) => reject(err));

  const isInstanceOf = (val, ctor) => {
    try {
      return vmReflectApply(vmFunctionHasInstance, ctor, [val]);
    } catch {
      return false;
    }
  };

  const isBrandMap = (val) => {
    try {
      vmReflectApply(vmMapSizeGetter, val, []);
      return true;
    } catch {
      return false;
    }
  };

  const isBrandSet = (val) => {
    try {
      vmReflectApply(vmSetSizeGetter, val, []);
      return true;
    } catch {
      return false;
    }
  };

  const isBrandDate = (val) => {
    try {
      vmReflectApply(vmDateGetTime, val, []);
      return true;
    } catch {
      return false;
    }
  };

  const toLowerSafe = (s) => vmReflectApply(vmStringToLowerCase, s, []);

  const MAX_FORMAT_DEPTH = 4;
  const MAX_FORMAT_ITEMS = 100;

  const formatFallback = (val, depth, ancestors) => {
    if (val === null) return "null";
    const t = typeof val;
    if (t === "undefined") return "undefined";
    if (t === "string") return depth === 0 ? val : vmJsonStringify(val);
    if (t === "number" || t === "boolean") return VmString(val);
    if (t === "bigint") return VmString(val) + "n";
    if (t === "symbol") {
      try {
        const s = vmReflectApply(vmSymbolToString, val, []);
        return typeof s === "string" ? s : "Symbol()";
      } catch {
        return "Symbol()";
      }
    }
    if (t === "function") {
      let name = "";
      try {
        const n = val.name;
        name = typeof n === "string" ? n : "";
      } catch {}
      return name ? "[Function: " + name + "]" : "[Function]";
    }
    if (isInstanceOf(val, VmError)) {
      try {
        const st = val.stack;
        if (typeof st === "string" && st.length > 0) return st;
        const nm = val.name;
        const ms = val.message;
        const safeName = typeof nm === "string" && nm.length > 0 ? nm : "Error";
        const safeMsg = typeof ms === "string" ? ms : "";
        return safeName + ": " + safeMsg;
      } catch {
        return "[Error]";
      }
    }
    if (isBrandDate(val)) {
      try {
        const iso = vmReflectApply(vmDateToISOString, val, []);
        return typeof iso === "string" ? iso : "Invalid Date";
      } catch {
        return "Invalid Date";
      }
    }
    if (isInstanceOf(val, VmRegExp)) {
      try {
        const reStr = vmReflectApply(vmRegExpToString, val, []);
        return typeof reStr === "string" ? reStr : "[RegExp]";
      } catch {
        return "[RegExp]";
      }
    }
    if (vmReflectApply(vmSetHas, ancestors, [val])) return "[Circular]";
    if (depth >= MAX_FORMAT_DEPTH) {
      let isArr = false;
      try { isArr = vmArrayIsArray(val); } catch {}
      return isArr ? "[Array]" : "[Object]";
    }

    vmReflectApply(vmSetAdd, ancestors, [val]);
    try {
      let isArr = false;
      try { isArr = vmArrayIsArray(val); } catch {}
      if (isArr) {
        let len = 0;
        try {
          const rawLen = val.length;
          len = typeof rawLen === "number" && vmNumberIsFinite(rawLen) && rawLen > 0 ? vmMathFloor(rawLen) : 0;
        } catch {
          return "[Array]";
        }
        const limit = vmMathMin(len, MAX_FORMAT_ITEMS);
        const parts = [];
        for (let i = 0; i < limit; i++) {
          let item;
          try {
            item = val[i];
          } catch {
            vmReflectApply(vmArrayPush, parts, ["[Throws]"]);
            continue;
          }
          vmReflectApply(vmArrayPush, parts, [formatFallback(item, depth + 1, ancestors)]);
        }
        if (len > limit) {
          vmReflectApply(vmArrayPush, parts, ["... " + (len - limit) + " more items"]);
        }
        return "[" + vmReflectApply(vmArrayJoin, parts, [", "]) + "]";
      }

      if (isBrandMap(val)) {
        const size = vmReflectApply(vmMapSizeGetter, val, []);
        const parts = [];
        let count = 0;
        let truncatedAdded = false;
        vmReflectApply(vmMapForEach, val, [
          (v, k) => {
            if (count >= MAX_FORMAT_ITEMS) {
              if (!truncatedAdded) {
                truncatedAdded = true;
                vmReflectApply(vmArrayPush, parts, ["... " + (size - count) + " more items"]);
              }
              return;
            }
            vmReflectApply(vmArrayPush, parts, [
              formatFallback(k, depth + 1, ancestors) + " => " + formatFallback(v, depth + 1, ancestors),
            ]);
            count++;
          },
        ]);
        return "Map(" + size + ") { " + vmReflectApply(vmArrayJoin, parts, [", "]) + " }";
      }

      if (isBrandSet(val)) {
        const size = vmReflectApply(vmSetSizeGetter, val, []);
        const parts = [];
        let count = 0;
        let truncatedAdded = false;
        vmReflectApply(vmSetForEach, val, [
          (v) => {
            if (count >= MAX_FORMAT_ITEMS) {
              if (!truncatedAdded) {
                truncatedAdded = true;
                vmReflectApply(vmArrayPush, parts, ["... " + (size - count) + " more items"]);
              }
              return;
            }
            vmReflectApply(vmArrayPush, parts, [formatFallback(v, depth + 1, ancestors)]);
            count++;
          },
        ]);
        return "Set(" + size + ") { " + vmReflectApply(vmArrayJoin, parts, [", "]) + " }";
      }

      let keys;
      try {
        keys = vmObjectKeys(val);
      } catch {
        return "[Object]";
      }
      if (keys.length === 0) return "{}";
      const limit = vmMathMin(keys.length, MAX_FORMAT_ITEMS);
      const parts = [];
      for (let i = 0; i < limit; i++) {
        const k = keys[i];
        let v;
        try {
          v = val[k];
        } catch {
          vmReflectApply(vmArrayPush, parts, [k + ": [Throws]"]);
          continue;
        }
        vmReflectApply(vmArrayPush, parts, [k + ": " + formatFallback(v, depth + 1, ancestors)]);
      }
      if (keys.length > limit) {
        vmReflectApply(vmArrayPush, parts, ["... " + (keys.length - limit) + " more keys"]);
      }
      return "{ " + vmReflectApply(vmArrayJoin, parts, [", "]) + " }";
    } finally {
      vmReflectApply(vmSetDelete, ancestors, [val]);
    }
  };

  const safeFormat = (v) => {
    try {
      if (typeof v === "string") return v;
      if (v === undefined) return "undefined";
      if (v === null) return "null";
      if (typeof v === "number" || typeof v === "boolean") return VmString(v);
      if (typeof v === "bigint") return VmString(v) + "n";
      if (
        typeof v === "symbol" ||
        typeof v === "function" ||
        isInstanceOf(v, VmError) ||
        isBrandMap(v) ||
        isBrandSet(v) ||
        isInstanceOf(v, VmRegExp)
      ) {
        const out = formatFallback(v, 0, new VmSet());
        return typeof out === "string" ? out : "[Unformattable]";
      }
      try {
        const serialized = vmJsonStringify(v, null, 2);
        if (typeof serialized === "string") return serialized;
      } catch {
        // Fall through to pure-JS cycle-safe formatter (never invokes util.inspect.custom).
      }
      const fallback = formatFallback(v, 0, new VmSet());
      return typeof fallback === "string" ? fallback : "[Unformattable]";
    } catch {
      return "[Unformattable]";
    }
  };

  const stripHostStackFrames = (st) => {
    if (typeof st !== "string" || st.length === 0) return st;
    try {
      const lines = vmReflectApply(vmStringSplit, st, ["\\n"]);
      const kept = [];
      for (let i = 0; i < lines.length; i++) {
        const line = lines[i];
        if (
          vmReflectApply(vmStringIndexOf, line, ["worker.mjs"]) !== -1 ||
          vmReflectApply(vmStringIndexOf, line, ["file:///"]) !== -1 ||
          vmReflectApply(vmStringIndexOf, line, ["node:internal"]) !== -1 ||
          vmReflectApply(vmStringIndexOf, line, ["node:readline"]) !== -1 ||
          vmReflectApply(vmStringIndexOf, line, ["node:events"]) !== -1
        ) {
          continue;
        }
        vmReflectApply(vmArrayPush, kept, [line]);
      }
      return kept.length > 0 ? vmReflectApply(vmArrayJoin, kept, ["\\n"]) : lines[0];
    } catch {
      return st;
    }
  };

  const safeFormatError = (err) => {
    if (err === undefined) return "undefined";
    if (err === null) return "null";
    try {
      if (typeof err === "object") {
        const st = err.stack;
        if (typeof st === "string" && st.length > 0) {
          return stripHostStackFrames(st);
        }
        const msg = err.message;
        if (typeof msg === "string" && msg.length > 0) {
          const nm = err.name;
          const safeName = typeof nm === "string" && nm.length > 0 ? nm : "Error";
          return safeName + ": " + msg;
        }
      }
    } catch {
      // Fall back to safe formatter.
    }
    return safeFormat(err);
  };

  const extractErrorMeta = (err) => {
    let code = "";
    let op = "";
    let outcome = "";
    if (err && typeof err === "object") {
      try {
        const c = err.code;
        if (typeof c === "string" && c.length > 0) code = c;
      } catch {}
      try {
        const o = err.operation;
        if (typeof o === "string" && o.length > 0) op = o;
      } catch {}
      try {
        const oc = err.outcome;
        if (typeof oc === "string" && oc.length > 0) outcome = oc;
      } catch {}
    }
    return { code, op, outcome };
  };

  const writeOut = (...args) => {
    const parts = [];
    for (let i = 0; i < args.length; i++) {
      vmReflectApply(vmArrayPush, parts, [safeFormat(args[i])]);
    }
    const line = vmReflectApply(vmArrayJoin, parts, [" "]);
    if (typeof line === "string") {
      _h.writeRaw(line);
    }
  };

  const writePrefixed = (prefix, args) => {
    const parts = [prefix];
    for (let i = 0; i < args.length; i++) {
      vmReflectApply(vmArrayPush, parts, [safeFormat(args[i])]);
    }
    const line = vmReflectApply(vmArrayJoin, parts, [" "]);
    if (typeof line === "string") {
      _h.writeRaw(line);
    }
  };

  const emitImageImpl = (target, depth) => {
    if (!target || depth > 4) return;
    if (typeof target === "string") {
      if (target.length > 0) _h.emitImage(target, "");
      return;
    }
    if (typeof target !== "object") return;

    // Single-read every candidate property into a local constant (zero TOCTOU double-reads).
    let pathVal;
    let idVal;
    let ssIdSnake;
    let ssIdCamel;
    try { pathVal = target.path; } catch { pathVal = undefined; }
    try { idVal = target.id; } catch { idVal = undefined; }
    try { ssIdSnake = target.screenshot_id; } catch { ssIdSnake = undefined; }
    try { ssIdCamel = target.screenshotId; } catch { ssIdCamel = undefined; }

    if (typeof pathVal === "string" && pathVal.length > 0) {
      const ssId =
        typeof idVal === "string" && idVal.length > 0 ? idVal
        : typeof ssIdSnake === "string" && ssIdSnake.length > 0 ? ssIdSnake
        : typeof ssIdCamel === "string" && ssIdCamel.length > 0 ? ssIdCamel
        : "";
      _h.emitImage(pathVal, ssId);
      return;
    }

    if (typeof ssIdSnake === "string" && ssIdSnake.length > 0) {
      _h.emitImage("", ssIdSnake);
      return;
    }
    if (typeof ssIdCamel === "string" && ssIdCamel.length > 0) {
      _h.emitImage("", ssIdCamel);
      return;
    }

    let shotLower;
    let shotUpper;
    let shotsArr;
    try { shotLower = target.screenshot; } catch { shotLower = undefined; }
    try { shotUpper = target.Screenshot; } catch { shotUpper = undefined; }
    try { shotsArr = target.screenshots; } catch { shotsArr = undefined; }

    let shotsIsArr = false;
    try { shotsIsArr = vmArrayIsArray(shotsArr); } catch {}

    if (typeof idVal === "string" && idVal.length > 0 && shotLower === undefined && shotUpper === undefined && !shotsIsArr) {
      _h.emitImage("", idVal);
      return;
    }

    const singleShot = shotLower || shotUpper;
    if (singleShot && typeof singleShot === "object") {
      emitImageImpl(singleShot, depth + 1);
      return;
    }

    if (shotsIsArr) {
      let len = 0;
      try {
        const rawLen = shotsArr.length;
        len = typeof rawLen === "number" && vmNumberIsFinite(rawLen) && rawLen > 0 ? vmMathFloor(rawLen) : 0;
      } catch {
        len = 0;
      }
      const limit = vmMathMin(len, 16);
      for (let i = 0; i < limit; i++) {
        let item;
        try { item = shotsArr[i]; } catch { continue; }
        emitImageImpl(item, depth + 1);
      }
      return;
    }

    let refreshed;
    try { refreshed = target.refreshedState; } catch { refreshed = undefined; }
    if (refreshed && typeof refreshed === "object") {
      emitImageImpl(refreshed, depth + 1);
    }
  };

  const emitImage = (target) => emitImageImpl(target, 0);

  // Opaque integer-ID timers (zero host Timeout object or host TypeError leaks).
  let nextTimerId = 1;
  const vmTimers = new VmMap();

  const MAX_ACTIVE_TIMERS = 256;
  const vmSetTimeout = (fn, ms, ...args) => {
    if (typeof fn !== "function") {
      throw new VmTypeError('The "callback" argument must be of type function.');
    }
    if (vmReflectApply(vmMapSizeGetter, vmTimers, []) >= MAX_ACTIVE_TIMERS) {
      throw new VmError("Too many active timers (limit " + MAX_ACTIVE_TIMERS + ").");
    }
    const rawMs = VmNumber(ms);
    const clampedMs = vmNumberIsFinite(rawMs) && rawMs > 0 ? vmMathMin(2147483647, vmMathFloor(rawMs)) : 0;
    const id = nextTimerId++;
    vmReflectApply(vmMapSet, vmTimers, [id, { fn, args }]);
    _h.scheduleTimer(id, clampedMs);
    return id;
  };

  const vmClearTimeout = (id) => {
    const numId = VmNumber(id);
    if (!vmNumberIsFinite(numId)) return;
    if (vmReflectApply(vmMapDelete, vmTimers, [numId])) {
      _h.cancelTimer(numId);
    }
  };

  const fireTimer = (id, ownerEvalId) => {
    const entry = vmReflectApply(vmMapGet, vmTimers, [id]);
    if (!entry) return;
    vmReflectApply(vmMapDelete, vmTimers, [id]);
    try {
      vmReflectApply(entry.fn, undefined, entry.args);
    } catch (err) {
      _h.reportBackgroundError("uncaughtException", safeFormatError(err), ownerEvalId);
    }
  };

  // VM-realm RPC bridge (zero host Promise, Error, or Object leaks).
  let nextRpcId = 1;
  const vmPendingRpc = new VmMap();

  const deliverRpc = (reqId, ok, payloadStr, errCode, errOp, errOutcome) => {
    const entry = vmReflectApply(vmMapGet, vmPendingRpc, [reqId]);
    if (!entry) return;
    vmReflectApply(vmMapDelete, vmPendingRpc, [reqId]);
    if (ok) {
      try {
        const parsed = payloadStr === "" || payloadStr === "null" ? null : vmJsonParse(payloadStr);
        entry.resolve(parsed);
      } catch (err) {
        entry.reject(new VmError("Failed to parse RPC response: " + safeFormatError(err)));
      }
    } else {
      const errText = typeof payloadStr === "string" && payloadStr.length > 0 ? payloadStr : "RPC call failed";
      const vmErr = new VmError(errText);
      try {
        if (typeof vmErr.stack === "string") {
          vmErr.stack = stripHostStackFrames(vmErr.stack);
        }
      } catch {}
      if (typeof errCode === "string" && errCode.length > 0) vmErr.code = errCode;
      if (typeof errOp === "string" && errOp.length > 0) vmErr.operation = errOp;
      if (typeof errOutcome === "string" && errOutcome.length > 0) vmErr.outcome = errOutcome;
      entry.reject(vmErr);
    }
  };

  const callHost = (method, args) => {
    const methodStr = typeof method === "string" ? method : VmString(method);
    let argsJson;
    if (args === undefined || args === null) {
      argsJson = "{}";
    } else {
      try {
        argsJson = vmJsonStringify(args);
      } catch (err) {
        return rejectedPromise(new VmTypeError("sky." + methodStr + " arguments must be JSON-serializable: " + safeFormatError(err)));
      }
      if (typeof argsJson !== "string") {
        argsJson = "{}";
      }
    }
    return new VmPromise((resolve, reject) => {
      const reqId = nextRpcId++;
      vmReflectApply(vmMapSet, vmPendingRpc, [reqId, { resolve, reject }]);
      _h.sendRpc(reqId, methodStr, argsJson);
    });
  };

  // Opt-in wrapped fetch (zero host Response / Headers / Error leaks).
  let nextFetchId = 1;
  const vmPendingFetch = new VmMap();

  const deliverFetch = (fetchId, ok, payloadStr) => {
    const entry = vmReflectApply(vmMapGet, vmPendingFetch, [fetchId]);
    if (!entry) return;
    vmReflectApply(vmMapDelete, vmPendingFetch, [fetchId]);
    if (!ok) {
      const errText = typeof payloadStr === "string" && payloadStr.length > 0 ? payloadStr : "fetch failed";
      const fetchErr = new VmError(errText);
      try {
        if (typeof fetchErr.stack === "string") {
          fetchErr.stack = stripHostStackFrames(fetchErr.stack);
        }
      } catch {}
      entry.reject(fetchErr);
      return;
    }
    try {
      const data = vmJsonParse(payloadStr);
      const headerMap = new VmMap();
      if (vmArrayIsArray(data.headers)) {
        for (let i = 0; i < data.headers.length; i++) {
          const pair = data.headers[i];
          if (vmArrayIsArray(pair) && pair.length >= 2) {
            const hk = toLowerSafe(VmString(pair[0]));
            const hv = VmString(pair[1]);
            vmReflectApply(vmMapSet, headerMap, [hk, hv]);
          }
        }
      }
      const vmHeaders = vmObjectFreeze(
        vmObjectAssign(vmObjectCreate(null), {
          get: (name) => {
            const key = toLowerSafe(VmString(name));
            return vmReflectApply(vmMapHas, headerMap, [key]) ? vmReflectApply(vmMapGet, headerMap, [key]) : null;
          },
          has: (name) => vmReflectApply(vmMapHas, headerMap, [toLowerSafe(VmString(name))]),
          entries: () => vmReflectApply(vmMapEntries, headerMap, []),
          keys: () => vmReflectApply(vmMapKeys, headerMap, []),
          values: () => vmReflectApply(vmMapValues, headerMap, []),
          forEach: (cb) =>
            vmReflectApply(vmMapForEach, headerMap, [
              (v, k) => cb(v, k, vmHeaders),
            ]),
        })
      );
      const bodyText = typeof data.bodyText === "string" ? data.bodyText : "";
      const vmResponse = vmObjectFreeze(
        vmObjectAssign(vmObjectCreate(null), {
          ok: Boolean(data.ok),
          status: VmNumber(data.status) || 0,
          statusText: typeof data.statusText === "string" ? data.statusText : "",
          url: typeof data.url === "string" ? data.url : "",
          headers: vmHeaders,
          text: () => resolvedPromise(bodyText),
          json: () => {
            try {
              return resolvedPromise(vmJsonParse(bodyText));
            } catch (err) {
              return rejectedPromise(new VmError("Invalid JSON response body: " + safeFormatError(err)));
            }
          },
        })
      );
      entry.resolve(vmResponse);
    } catch (err) {
      entry.reject(new VmError("Failed to decode fetch response: " + safeFormatError(err)));
    }
  };

  const vmFetch = (input, init) => {
    let urlStr;
    try {
      if (typeof input === "string") {
        urlStr = input;
      } else if (input && typeof input === "object") {
        // Single-read input.url into a local constant (zero TOCTOU double-read).
        const candidateUrl = input.url;
        urlStr = typeof candidateUrl === "string" ? candidateUrl : VmString(input);
      } else {
        urlStr = VmString(input);
      }
    } catch (err) {
      return rejectedPromise(new VmTypeError("Invalid fetch URL: " + safeFormatError(err)));
    }
    if (typeof urlStr !== "string") {
      return rejectedPromise(new VmTypeError("fetch URL must be a string."));
    }

    let initJson = "{}";
    if (init != null) {
      if (typeof init !== "object" || vmArrayIsArray(init)) {
        return rejectedPromise(new VmTypeError("fetch options must be an object."));
      }
      const cleanInit = vmObjectCreate(null);
      try {
        const initMethod = init.method;
        const initBody = init.body;
        const initHeaders = init.headers;
        if (initMethod != null) cleanInit.method = VmString(initMethod);
        if (initBody != null) cleanInit.body = VmString(initBody);
        if (initHeaders != null && typeof initHeaders === "object") {
          const hdrs = vmObjectCreate(null);
          const forEachFn = initHeaders.forEach;
          if (typeof forEachFn === "function") {
            vmReflectApply(forEachFn, initHeaders, [
              (v, k) => {
                hdrs[VmString(k)] = VmString(v);
              },
            ]);
          } else {
            const keys = vmObjectKeys(initHeaders);
            for (let i = 0; i < keys.length; i++) {
              hdrs[keys[i]] = VmString(initHeaders[keys[i]]);
            }
          }
          cleanInit.headers = hdrs;
        }
        initJson = vmJsonStringify(cleanInit);
      } catch (err) {
        return rejectedPromise(new VmTypeError("fetch options must be JSON-serializable: " + safeFormatError(err)));
      }
      if (typeof initJson !== "string") {
        initJson = "{}";
      }
    }

    return new VmPromise((resolve, reject) => {
      const fetchId = nextFetchId++;
      vmReflectApply(vmMapSet, vmPendingFetch, [fetchId, { resolve, reject }]);
      _h.sendFetch(fetchId, urlStr, initJson);
    });
  };

  const normalizeWindowArg = (input) => {
    if (input == null) return vmObjectCreate(null);
    if (typeof input === "number") {
      const out = vmObjectCreate(null);
      out.window_id = input;
      return out;
    }
    if (typeof input === "object" && !vmArrayIsArray(input)) {
      const out = vmObjectAssign(vmObjectCreate(null), input);
      // Resolve window_id in strict priority: explicit window_id -> nested window.id -> windowId -> numeric WindowInfo.id
      if (out.window_id == null) {
        const nestedWin = out.window;
        if (nestedWin && typeof nestedWin === "object") {
          const nestedId = nestedWin.id;
          if (typeof nestedId === "number") {
            out.window_id = nestedId;
          }
        }
        if (out.window_id == null) {
          const winIdCamel = out.windowId;
          const ownId = out.id;
          if (typeof winIdCamel === "number") {
            out.window_id = winIdCamel;
          } else if (typeof ownId === "number") {
            out.window_id = ownId;
          }
        }
      }
      const ssIdCamel = out.screenshotId;
      if (ssIdCamel != null && out.screenshot_id == null) {
        out.screenshot_id = ssIdCamel;
      }
      const afterIdCamel = out.afterId;
      if (afterIdCamel != null && out.after_id == null && out.after_screenshot_id == null) {
        out.after_screenshot_id = afterIdCamel;
      }
      const afterIdSnake = out.after_id;
      if (afterIdSnake != null && out.after_screenshot_id == null) {
        out.after_screenshot_id = afterIdSnake;
      }
      const sxCamel = out.scrollX;
      if (sxCamel != null && out.scroll_x == null) out.scroll_x = sxCamel;
      const syCamel = out.scrollY;
      if (syCamel != null && out.scroll_y == null) out.scroll_y = syCamel;
      const mouseBtn = out.mouse_button;
      if (mouseBtn != null && out.button == null) out.button = mouseBtn;
      return out;
    }
    return input;
  };

  const callAction = async (method, opts) => {
    const norm = normalizeWindowArg(opts);
    let shouldEmit = false;
    if (norm && typeof norm === "object" && !vmArrayIsArray(norm)) {
      shouldEmit = norm.emit === true;
      delete norm.emit;
    }
    const res = await callHost(method, norm);
    if (shouldEmit && res && res.refreshedState && vmArrayIsArray(res.refreshedState.screenshots)) {
      emitImage(res.refreshedState);
    }
    return res;
  };

  const sky = vmObjectFreeze(
    vmObjectAssign(vmObjectCreate(null), {
      target: "windows",
      list_apps: (opts) => callHost("list_apps", opts === undefined || opts === null ? {} : opts),
      launch_app: (opts) => callHost("launch_app", typeof opts === "string" ? { app: opts } : (opts === undefined || opts === null ? {} : opts)),
      list_windows: (opts) => callHost("list_windows", opts === undefined || opts === null ? {} : opts),
      get_window: (input) => callHost("get_window", normalizeWindowArg(input)),
      activate_window: (input) => callHost("activate_window", normalizeWindowArg(input)),

      async get_window_state(opts) {
        const norm = normalizeWindowArg(opts);
        let shouldEmit = false;
        if (norm && typeof norm === "object" && !vmArrayIsArray(norm)) {
          shouldEmit = norm.emit === true;
          delete norm.emit;
        }
        const res = await callHost("get_window_state", norm);
        if (shouldEmit && res && vmArrayIsArray(res.screenshots)) {
          emitImage(res);
        }
        return res;
      },

      async inspect_region(opts) {
        const norm = normalizeWindowArg(opts);
        let shouldEmit = false;
        if (norm && typeof norm === "object" && !vmArrayIsArray(norm)) {
          shouldEmit = norm.emit === true;
          delete norm.emit;
        }
        const res = await callHost("inspect_region", norm);
        if (res && typeof res === "object") {
          if (res.screenshot === undefined && res.Screenshot !== undefined) {
            res.screenshot = res.Screenshot;
          }
          if (res.ocrText === undefined && res.OcrText !== undefined) {
            res.ocrText = res.OcrText;
          }
          if (res.ocr === undefined && res.Ocr !== undefined) {
            res.ocr = res.Ocr;
          }
          if (shouldEmit && res.screenshot) {
            emitImage(res.screenshot);
          }
        }
        return res;
      },

      click: (opts) => callAction("click", opts),
      set_value: (opts) => callAction("set_value", opts),
      type_text: (opts) => callAction("type_text", opts),
      press_key: (opts) => callAction("press_key", opts),
      hold_key: (opts) => callAction("hold_key", opts),
      mouse_relative: (opts) => callAction("mouse_relative", opts),
      scroll: (opts) => callAction("scroll", opts),
      drag: (opts) => callAction("drag", opts),
      secondary_action: (opts) => callAction("secondary_action", opts),
      perform_secondary_action: (opts) => callAction("secondary_action", opts),
      sequence: (opts) => callAction("sequence", opts),

      async screenshot(opts) {
        const safeOpts = opts && typeof opts === "object" && !vmArrayIsArray(opts) ? opts : vmObjectCreate(null);
        const clean = vmObjectAssign(vmObjectCreate(null), safeOpts);
        const shouldEmit = clean.emit === true;
        delete clean.emit;
        const res = await callHost("screenshot", clean);
        const shot = res && (res.screenshot || res.Screenshot);
        if (shouldEmit && shot) {
          emitImage(shot);
        }
        return res;
      },

      release_all_inputs: (opts) => callHost("release_all_inputs", typeof opts === "boolean" ? { release_common_modifiers: opts } : (opts === undefined || opts === null ? {} : opts)),

      read_pixels: (opts) => callHost("read_pixels", normalizeWindowArg(opts)),

      async wait_for_pixels(opts) {
        const norm = normalizeWindowArg(opts);
        if (!norm || typeof norm !== "object" || vmArrayIsArray(norm)) {
          const e = new VmTypeError("sky.wait_for_pixels requires an options object.");
          e.code = "INVALID_ARGUMENT";
          e.operation = "wait_for_pixels";
          e.outcome = "none";
          throw e;
        }
        const matchFn = norm.match;
        if (typeof matchFn !== "function") {
          const e = new VmTypeError("sky.wait_for_pixels requires a synchronous match(colors) function.");
          e.code = "INVALID_ARGUMENT";
          e.operation = "wait_for_pixels";
          e.outcome = "none";
          throw e;
        }
        const rawTimeout = norm.timeout_ms == null ? 5000 : VmNumber(norm.timeout_ms);
        const timeoutMs = vmNumberIsFinite(rawTimeout) && rawTimeout >= 0 ? vmMathMin(60000, vmMathFloor(rawTimeout)) : 5000;
        const rawInterval = norm.interval_ms == null ? 50 : VmNumber(norm.interval_ms);
        const intervalMs = vmNumberIsFinite(rawInterval) && rawInterval > 0 ? vmMathMax(15, vmMathMin(1000, vmMathFloor(rawInterval))) : 50;

        const baseArgs = vmObjectCreate(null);
        if (norm.window_id != null) baseArgs.window_id = norm.window_id;
        baseArgs.points = norm.points;
        if (norm.prefer_wgc != null) baseArgs.prefer_wgc = norm.prefer_wgc;

        const startMs = vmReflectApply(vmDateGetTime, new VmDate(), []);
        const deadline = startMs + timeoutMs;
        let lastSerial = 0;

        while (true) {
          const callArgs = vmObjectAssign(vmObjectCreate(null), baseArgs);
          if (lastSerial > 0) {
            const rem = deadline - vmReflectApply(vmDateGetTime, new VmDate(), []);
            if (rem <= 0) {
              const e = new VmError("sky.wait_for_pixels timed out after " + timeoutMs + "ms.");
              e.code = "TIMEOUT";
              e.operation = "wait_for_pixels";
              e.outcome = "none";
              throw e;
            }
            callArgs.after_serial = lastSerial;
            callArgs.wait_ms = vmMathMax(15, vmMathMin(intervalMs, rem));
          }
          const res = await callHost("read_pixels", callArgs);
          const colors = res && vmArrayIsArray(res.colors) ? res.colors : [];
          lastSerial = res && typeof res.serial === "number" && res.serial > 0 ? res.serial : 0;
          const matched = vmReflectApply(matchFn, undefined, [colors, res]);
          if (typeof matched !== "boolean") {
            const e = new VmTypeError("sky.wait_for_pixels match(colors) predicate must return a boolean.");
            e.code = "INVALID_ARGUMENT";
            e.operation = "wait_for_pixels";
            e.outcome = "none";
            throw e;
          }
          if (matched) {
            const nowMs = vmReflectApply(vmDateGetTime, new VmDate(), []);
            return vmObjectAssign(vmObjectCreate(null), res, {
              matched: true,
              elapsedMs: vmMathMax(0, nowMs - startMs),
            });
          }
          const nowMs = vmReflectApply(vmDateGetTime, new VmDate(), []);
          const remaining = deadline - nowMs;
          if (timeoutMs === 0 || remaining <= 0) {
            const e = new VmError("sky.wait_for_pixels timed out after " + timeoutMs + "ms.");
            e.code = "TIMEOUT";
            e.operation = "wait_for_pixels";
            e.outcome = "none";
            throw e;
          }
          if (lastSerial === 0) {
            await new VmPromise((r) => vmSetTimeout(r, vmMathMin(intervalMs, remaining)));
          }
        }
      },

      wait_for: (opts) => callHost("wait_for", normalizeWindowArg(opts)),

      async wait_for_change(opts) {
        const norm = normalizeWindowArg(opts);
        let shouldEmit = false;
        if (norm && typeof norm === "object" && !vmArrayIsArray(norm)) {
          shouldEmit = norm.emit === true;
          delete norm.emit;
        }
        const res = await callHost("wait_for_change", norm);
        if (shouldEmit && res && res.screenshot) {
          emitImage(res.screenshot);
        }
        return res;
      },

      wait: (opts) => callHost("wait", typeof opts === "number" ? { ms: opts } : (opts === undefined || opts === null ? {} : opts)),
    })
  );

  const sleep = (ms) => new VmPromise((r) => vmSetTimeout(r, vmMathMax(0, vmMathMin(30000, VmNumber(ms) || 0))));

  globalThis.sky = sky;
  globalThis.write = writeOut;
  globalThis.emitImage = emitImage;
  globalThis.sleep = sleep;
  globalThis.nodeRepl = vmObjectFreeze(
    vmObjectAssign(vmObjectCreate(null), { write: writeOut, emitImage })
  );
  globalThis.console = vmObjectFreeze(
    vmObjectAssign(vmObjectCreate(null), {
      log: writeOut,
      info: writeOut,
      warn: (...a) => writePrefixed("[warn]", a),
      error: (...a) => writePrefixed("[error]", a),
    })
  );
  globalThis.setTimeout = vmSetTimeout;
  globalThis.clearTimeout = vmClearTimeout;
  if (_h.allowFetch && typeof _h.sendFetch === "function") {
    globalThis.fetch = vmFetch;
  }

  const runCell = (id, cellFn) => {
    let promise;
    try {
      promise = cellFn();
    } catch (err) {
      const meta = extractErrorMeta(err);
      _h.reportEvalResult(id, false, true, "", safeFormatError(err), meta.code, meta.op, meta.outcome);
      return;
    }
    vmReflectApply(vmPromiseThen, promise, [
      (val) => {
        try {
          const isUndef = val === undefined;
          const formatted = isUndef ? "" : safeFormat(val);
          _h.reportEvalResult(id, true, isUndef, typeof formatted === "string" ? formatted : "", "", "", "", "");
        } catch (err) {
          const meta = extractErrorMeta(err);
          _h.reportEvalResult(id, false, true, "", safeFormatError(err), meta.code, meta.op, meta.outcome);
        }
      },
      (err) => {
        const meta = extractErrorMeta(err);
        _h.reportEvalResult(id, false, true, "", safeFormatError(err), meta.code, meta.op, meta.outcome);
      },
    ]);
  };

  const createImportDisabledError = () => new VmTypeError("Dynamic import() is disabled in computer_js.");

  return vmObjectFreeze(
    vmObjectAssign(vmObjectCreate(null), {
      runCell,
      fireTimer,
      deliverRpc,
      deliverFetch,
      formatError: safeFormatError,
      createImportDisabledError,
    })
  );
})();
`,
  {
    filename: "computer_js_bootstrap.mjs",
    importModuleDynamically() {
      throw new TypeError("Dynamic import() is disabled in computer_js.");
    },
  }
);

vmBridge = bootstrapScript.runInContext(vmContext);

function handleEval(id, code) {
  activeEvalId = id;
  evalWriteBytes = 0;
  evalWriteLimitWarned = false;
  try {
    const lbl = "__cell_lbl_" + crypto.randomBytes(16).toString("hex");
    const wrapped = `'use strict';\n(async function () {\n${lbl}: {\n${code}\n;break ${lbl};\n}\n})`;
    const script = new vm.Script(wrapped, {
      filename: `computer_js_cell_${id}.mjs`,
      importModuleDynamically() {
        throw vmBridge.createImportDisabledError();
      },
    });
    const cellFn = script.runInContext(vmContext);
    if (typeof cellFn !== "function") {
      throw new Error("Cell compilation did not produce a function.");
    }
    vmBridge.runCell(id, cellFn);
  } catch (err) {
    reportEvalResult(id, false, true, "", safeHostErrorString(err));
  }
}

process.on("unhandledRejection", (reason) => {
  reportBackgroundError("Unhandled promise rejection", safeHostErrorString(reason));
});

process.on("uncaughtException", (err) => {
  reportBackgroundError("Uncaught exception", safeHostErrorString(err));
});

rl.on("close", () => {
  stdinClosed = true;
  if (activeEvalId === null) {
    exitCleanly();
  } else {
    // Allow already-settled microtasks (e.g. piped single-shot eval) to flush eval_result,
    // then force-exit even if active timers/handles remain.
    setImmediate(exitCleanly);
  }
});

rl.on("line", (line) => {
  if (!line || !line.trim()) return;
  let msg;
  try {
    msg = hostJsonParse(line);
  } catch {
    return;
  }
  if (!msg || typeof msg !== "object") return;

  if (msg.type === "rpc_result") {
    const reqId = Number(msg.reqId);
    const ownerEvalId = hostRpcOwners.get(reqId);
    hostRpcOwners.delete(reqId);
    if (ownerEvalId !== undefined && (abortedEvalIds.has(ownerEvalId) || ownerEvalId !== activeEvalId)) {
      return;
    }
    const payload = msg.ok
      ? (msg.result === undefined ? "null" : hostJsonStringify(msg.result))
      : String(msg.error || "RPC call failed");
    const errCode = !msg.ok && typeof msg.code === "string" ? msg.code : "";
    const errOp = !msg.ok && typeof msg.operation === "string" ? msg.operation : "";
    const errOutcome = !msg.ok && typeof msg.outcome === "string" ? msg.outcome : "";
    try {
      vmBridge.deliverRpc(reqId, Boolean(msg.ok), payload, errCode, errOp, errOutcome);
    } catch (err) {
      reportBackgroundError("uncaughtException", safeHostErrorString(err), ownerEvalId);
    }
  } else if (msg.type === "eval") {
    handleEval(msg.id, typeof msg.code === "string" ? msg.code : "");
  }
});

sendMsg(makeFrame({ type: "ready" }));
