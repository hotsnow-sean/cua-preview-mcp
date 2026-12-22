#!/usr/bin/env node
/*
 * cua-preview-mcp: a transparent MCP stdio proxy around `cua-driver mcp`.
 *
 * - Relays every JSON-RPC message untouched in both directions.
 * - Watches tools/call requests and their results:
 *     * when a result reveals the window being operated (Current view … window N / Windows: {"N":…}),
 *       it launches (or reuses) `cua-preview.exe watch <hwnd>` for that window;
 *     * when a `computer` call carries point-based actions, it posts the pointer position
 *       (and click flag) to the preview's local HTTP port so the preview shows the agent pointer.
 * - Idle previews are closed automatically.
 *
 * Usage (as an MCP stdio server command):
 *     node cua-preview-mcp.js [--driver <cua-driver.exe>] [--preview-exe <cua-preview.exe>]
 *                             [--idle-ms 180000] [--no-preview] [--log <file>]
 */
'use strict';

const { spawn } = require('child_process');
const http = require('http');
const path = require('path');
const fs = require('fs');

const argv = process.argv.slice(2);
function argVal(name, def) {
  const i = argv.indexOf(name);
  return i >= 0 && argv[i + 1] ? argv[i + 1] : def;
}

const noPreview = argv.includes('--no-preview');
const idleMs = parseInt(argVal('--idle-ms', process.env.CUA_PREVIEW_IDLE_MS || '180000'), 10) || 180000;
const previewEdge = String(Math.max(240, Math.min(720, parseInt(argVal('--edge', process.env.CUA_PREVIEW_EDGE || '360'), 10) || 360)));

function defaultDriver() {
  const cands = [];
  if (process.env.CUA_DRIVER_EXE) cands.push(process.env.CUA_DRIVER_EXE);
  if (process.env.LOCALAPPDATA) cands.push(path.join(process.env.LOCALAPPDATA, 'Programs', 'Cua', 'cua-driver', 'bin', 'cua-driver.exe'));
  for (const p of cands) if (fs.existsSync(p)) return p;
  return 'cua-driver';
}
const driver = argVal('--driver', defaultDriver());
const previewExe = argVal('--preview-exe', process.env.CUA_PREVIEW_EXE || path.join(__dirname, 'cua-preview.exe'));
const logPath = argVal('--log', path.join(__dirname, 'cua-preview-mcp.log'));

function log(s) {
  try { fs.appendFileSync(logPath, new Date().toTimeString().slice(0, 8) + ' ' + s + '\n'); } catch (e) { /* ignore */ }
}

if (!noPreview && !fs.existsSync(previewExe)) log('preview exe not found: ' + previewExe + ' (preview disabled)');

// ---------- relay to cua-driver mcp ----------
const child = spawn(driver, ['mcp'], { stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true });
child.on('error', (e) => { log('spawn driver failed: ' + e.message); process.stderr.write('cua-preview-mcp: failed to start ' + driver + ': ' + e.message + '\n'); process.exit(1); });
child.on('exit', (code) => { log('driver exited ' + code); process.exit(0); });
child.stderr.on('data', (d) => { try { process.stderr.write(d); } catch (e) {} });
try { child.stdin.on('error', () => {}); } catch (e) {}

// ---------- line sniffers ----------
function makeSniffer(onLine) {
  let buf = Buffer.alloc(0);
  return {
    push(chunk) {
      buf = buf.length ? Buffer.concat([buf, chunk]) : chunk;
      let idx;
      while ((idx = buf.indexOf(10)) >= 0) {
        const line = buf.slice(0, idx).toString('utf8').replace(/\r$/, '');
        buf = buf.slice(idx + 1);
        try { onLine(line); } catch (e) { /* never break relay */ }
      }
    }
  };
}

const pending = new Map(); // request id -> {name, args}
let lastWindow = null;
let lastShot = null;        // {w,h} of the latest screenshot for the last window

const outSniff = makeSniffer((line) => {
  let m; try { m = JSON.parse(line); } catch (e) { return; }
  if (!m || m.method !== 'tools/call' || m.id === undefined) return;
  const name = m.params && m.params.name;
  const args = (m.params && m.params.arguments) || {};
  pending.set(m.id, { name, args });
});

const inSniff = makeSniffer((line) => {
  let m; try { m = JSON.parse(line); } catch (e) { return; }
  if (!m || m.id === undefined || !m.result) return;
  const p = pending.get(m.id);
  if (!p) return;
  pending.delete(m.id);
  try { onResultOfCall(p, m.result); } catch (e) { log('handleResult err ' + e.message); }
});

function onResultOfCall(p, result) {
  const content = (result && result.content) || [];
  const texts = content.filter((c) => c.type === 'text').map((c) => c.text || '').join('\n');
  let hwnd = null;
  let mm = texts.match(/Current view \d+\s*·\s*window (\d+)/);
  if (mm) hwnd = mm[1];
  if (!hwnd) {
    mm = texts.match(/Windows:\s*\{"(\d+)"/);
    if (mm) hwnd = mm[1];
  }
  let shot = null;
  for (const c of content) {
    if (c.type === 'image' && c.data) {
      try {
        const b = Buffer.from(String(c.data).slice(0, 200), 'base64');
        if (b.length >= 24 && b[0] === 0x89 && b[1] === 0x50) shot = { w: b.readUInt32BE(16), h: b.readUInt32BE(20) };
      } catch (e) {}
    }
  }
  if (shot && hwnd) lastShot = shot;
  else if (shot && !lastShot) lastShot = shot;
  if (hwnd) {
    lastWindow = hwnd;
    ensurePreview(hwnd).catch(() => {});
  }
  if (p.name === 'computer' && hwnd) {
    const actions = (p.args && p.args.actions) || [];
    const events = extractEvents(actions);
    const useShot = shot || (String(lastWindow) === String(hwnd) ? lastShot : null);
    if (events.length && useShot) postEvents(hwnd, events, useShot).catch(() => {});
  }
}

function extractEvents(actions) {
  const evs = [];
  if (!Array.isArray(actions)) return evs;
  const pushPoint = (obj, click) => {
    if (obj && Array.isArray(obj.point) && obj.point.length >= 2) {
      const x = Number(obj.point[0]), y = Number(obj.point[1]);
      if (isFinite(x) && isFinite(y)) evs.push({ x, y, click: !!click });
    }
  };
  for (const a of actions) {
    if (!a || typeof a !== 'object') continue;
    if (a.click) pushPoint(a.click, true);
    if (a.double_click) pushPoint(a.double_click, true);
    if (a.right_click) pushPoint(a.right_click, true);
    if (a.type) pushPoint(a.type, false);
    if (Array.isArray(a.hover) && a.hover.length >= 2) evs.push({ x: Number(a.hover[0]), y: Number(a.hover[1]), click: false });
    if (Array.isArray(a.drag) && a.drag.length >= 4) {
      evs.push({ x: Number(a.drag[0]), y: Number(a.drag[1]), click: false });
      evs.push({ x: Number(a.drag[2]), y: Number(a.drag[3]), click: true });
    }
    if (a.scroll && typeof a.scroll === 'object' && a.scroll.x !== undefined && a.scroll.y !== undefined) {
      evs.push({ x: Number(a.scroll.x), y: Number(a.scroll.y), click: false });
    }
  }
  return evs.filter((e) => isFinite(e.x) && isFinite(e.y));
}

// ---------- preview manager ----------
const PREVIEW_PORT_BASE = 8790;
const PREVIEW_PORT_SPAN = 30;
const previews = new Map(); // hwnd -> {proc, port, lastUsed, pending}

function httpJson(port, method, p, body, timeout) {
  return new Promise((resolve) => {
    const payload = body === undefined ? '' : JSON.stringify(body);
    let done = false;
    const finish = (v) => { if (!done) { done = true; resolve(v); } };
    let req;
    try {
      req = http.request({
        host: '127.0.0.1', port, path: p, method,
        headers: payload ? { 'Content-Type': 'application/json', 'Content-Length': Buffer.byteLength(payload) } : {},
        timeout: timeout || 800
      }, (res) => {
        let d = '';
        res.on('data', (c) => (d += c));
        res.on('end', () => finish(d));
      });
      req.on('error', () => finish(null));
      req.on('timeout', () => { try { req.destroy(); } catch (e) {} finish(null); });
      if (payload) req.write(payload);
      req.end();
    } catch (e) { finish(null); }
  });
}

async function findPortFor(hwnd) {
  for (let i = 0; i < PREVIEW_PORT_SPAN; i++) {
    const port = PREVIEW_PORT_BASE + i;
    const d = await httpJson(port, 'GET', '/status', undefined, 400);
    if (!d) continue;
    try {
      const j = JSON.parse(d);
      if (j && String(j.hwnd) === String(hwnd)) return port;
    } catch (e) {}
  }
  return null;
}

function ensurePreview(hwnd) {
  if (noPreview || !fs.existsSync(previewExe)) return Promise.resolve(null);
  const key = String(hwnd);
  let e = previews.get(key);
  if (e) {
    e.lastUsed = Date.now();
    if (e.port) return Promise.resolve(e.port);
    if (e.pending) return e.pending;
  } else {
    let proc;
    try {
      proc = spawn(previewExe, ['watch', key, previewEdge, '--port', String(PREVIEW_PORT_BASE)], { detached: true, stdio: 'ignore', windowsHide: false });
      proc.unref();
    } catch (err) { log('spawn preview failed: ' + err.message); return Promise.resolve(null); }
    e = { proc, port: null, lastUsed: Date.now(), pending: null };
    previews.set(key, e);
    log('spawn preview for hwnd ' + key + ' pid ' + proc.pid);
  }
  e.pending = (async () => {
    let port = null;
    for (let i = 0; i < 20 && !port; i++) {
      port = await findPortFor(key);
      if (!port) await sleep(150);
    }
    e.port = port;
    e.pending = null;
    log('preview ' + key + ' port ' + port);
    return port;
  })();
  return e.pending;
}

async function postEvents(hwnd, events, shot) {
  if (!shot || !shot.w || !shot.h) return;
  const port = await ensurePreview(hwnd);
  if (!port) return;
  for (const ev of events) {
    const rx = ev.x / shot.w, ry = ev.y / shot.h;
    if (!(rx >= -0.02 && rx <= 1.02 && ry >= -0.02 && ry <= 1.02)) continue;
    const body = { rx: +rx.toFixed(4), ry: +ry.toFixed(4) };
    if (ev.click) body.click = true;
    await httpJson(port, 'POST', '/pointer', body, 600);
    await sleep(25);
  }
}

function sleep(ms) { return new Promise((r) => setTimeout(r, ms)); }

// idle cleanup
setInterval(() => {
  const now = Date.now();
  for (const [key, e] of previews) {
    if (now - e.lastUsed > idleMs) {
      log('idle close preview ' + key);
      try { e.proc.kill(); } catch (err) {}
      previews.delete(key);
    }
  }
}, Math.min(15000, Math.max(2000, idleMs))).unref();

function killPreviews() {
  for (const [, e] of previews) { try { e.proc.kill(); } catch (err) {} }
  previews.clear();
}
process.on('SIGINT', () => { killPreviews(); process.exit(0); });
process.on('SIGTERM', () => { killPreviews(); process.exit(0); });
process.on('exit', () => { killPreviews(); });

// ---------- wire streams ----------
process.stdin.on('data', (chunk) => {
  try { child.stdin.write(chunk); } catch (e) {}
  outSniff.push(chunk);
});
process.stdin.on('end', () => { try { child.stdin.end(); } catch (e) {} });
process.stdin.on('error', () => {});
child.stdout.on('data', (chunk) => {
  try { process.stdout.write(chunk); } catch (e) {}
  inSniff.push(chunk);
});
process.stdout.on('error', () => {});
log('started proxy driver=' + driver + ' previewExe=' + previewExe);
