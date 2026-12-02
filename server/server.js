require('dotenv').config();
const crypto = require('crypto');
const fs = require('fs');
const path = require('path');
const express = require('express');
const http = require('http');
const { DatabaseSync } = require('node:sqlite');
const { WebSocketServer } = require('ws');

const HTTP_PORT = process.env.HTTP_PORT || 3000;
const WS_PORT = process.env.WS_PORT || 8080;
const DB_PATH = process.env.DB_PATH || path.join(__dirname, 'data', 'pins.db');

// --- PIN store ---------------------------------------------------------------
// Each PIN is its own channel: a trigger for a PIN reaches only the sockets that
// connected with it. The oldest PIN is the default for triggers that name none,
// so the .env PIN (seeded first) keeps old webhooks and clients working.

fs.mkdirSync(path.dirname(DB_PATH), { recursive: true });
const db = new DatabaseSync(DB_PATH);
db.exec(`CREATE TABLE IF NOT EXISTS pins (
  pin TEXT PRIMARY KEY,
  created_at TEXT NOT NULL,
  last_used_at TEXT
)`);

const now = () => new Date().toISOString();
const normalizePin = (pin) => String(pin || '').trim().toLowerCase();

const findPin = db.prepare('SELECT pin FROM pins WHERE pin = ?');
const firstPin = db.prepare('SELECT pin FROM pins ORDER BY created_at, rowid LIMIT 1');
const insertPin = db.prepare('INSERT OR IGNORE INTO pins (pin, created_at) VALUES (?, ?)');
const touchPin = db.prepare('UPDATE pins SET last_used_at = ? WHERE pin = ?');

if (process.env.PIN) insertPin.run(normalizePin(process.env.PIN), now());

const isValidPin = (pin) => !!pin && !!findPin.get(pin);
const defaultPin = () => firstPin.get()?.pin ?? null;

if (!defaultPin()) {
  console.warn('WARNING: No PINs yet — WebSocket is open to anyone until one is created.');
}

// 8 Crockford base32 characters = 40 bits; no i/l/o/u to misread.
const ALPHABET = '0123456789abcdefghjkmnpqrstvwxyz';
function generatePin() {
  for (;;) {
    let n = BigInt('0x' + crypto.randomBytes(5).toString('hex'));
    let pin = '';
    for (let i = 0; i < 8; i++) {
      pin = ALPHABET[Number(n & 31n)] + pin;
      n >>= 5n;
    }
    if (insertPin.run(pin, now()).changes) return pin;
  }
}

// Creating a PIN needs no auth, so cap it per address to keep the table small.
const PIN_LIMIT = 20;
const PIN_WINDOW_MS = 60 * 60 * 1000;
const pinRequests = new Map();
function pinRateLimited(ip) {
  const t = Date.now();
  const recent = (pinRequests.get(ip) || []).filter((at) => t - at < PIN_WINDOW_MS);
  recent.push(t);
  pinRequests.set(ip, recent);
  if (pinRequests.size > 10000) pinRequests.clear();
  return recent.length > PIN_LIMIT;
}

// --- Servers -----------------------------------------------------------------

const app = express();
const httpServer = http.createServer(app);

const wsServer = http.createServer();
// Check the PIN during the HTTP upgrade so a wrong or missing PIN gets a 401
// and never becomes an open socket. Messages are one short "Play <sound>"
// line, so cap frames at 64 KB instead of ws's 100 MiB default.
const wss = new WebSocketServer({
  server: wsServer,
  maxPayload: 64 * 1024,
  verifyClient: (info, done) => {
    const pin = normalizePin(new URL(info.req.url, 'ws://base').searchParams.get('pin'));
    info.req.pin = pin || null;
    if (!defaultPin()) return done(true);
    if (isValidPin(pin)) return done(true);
    console.log('Rejected connection: wrong or missing PIN');
    done(false, 401, 'Unauthorized');
  },
});

const clients = new Map(); // ws -> pin (null while no PINs exist)

wss.on('connection', (ws, req) => {
  clients.set(ws, req.pin);
  if (req.pin) touchPin.run(now(), req.pin);
  console.log(`WebSocket client connected (total: ${clients.size})`);
  ws.on('close', () => {
    clients.delete(ws);
    console.log(`Client disconnected (total: ${clients.size})`);
  });
  ws.on('error', () => clients.delete(ws));
});

// Registered before the trigger routes so it is not taken for a sound name.
app.post('/bingbong/new-pin', (req, res) => {
  // Production sits behind Cloudflare; X-Forwarded-For is client-controlled.
  const ip = req.get('cf-connecting-ip') || req.socket.remoteAddress;
  if (pinRateLimited(ip)) {
    return res.status(429).json({ error: 'Too many PINs requested, try again later' });
  }
  const pin = generatePin();
  console.log('Created a new PIN');
  res.json({ pin });
});

// The PIN goes last: /bingbong/<sound>/<pin> (or ?pin=). Without one, the
// trigger goes to the default PIN, as the old single-PIN server did.
function trigger(req, res) {
  // A proxy can hand over "den/<pin>" as one segment (an encoded %2F); split it.
  let sound = req.params.sound;
  let pinPart = req.params.pin;
  const slash = sound.lastIndexOf('/');
  if (pinPart === undefined && slash >= 0) {
    pinPart = sound.slice(slash + 1);
    sound = sound.slice(0, slash);
  }
  const given = normalizePin(pinPart ?? req.query.pin);
  const fallback = defaultPin();
  const pin = given || fallback;

  if (given && !isValidPin(given)) {
    return res.status(401).json({ error: 'Unknown PIN' });
  }
  if (pin) touchPin.run(now(), pin);

  const message = `Play ${sound}`;
  let sent = 0;
  for (const [client, clientPin] of clients) {
    // While no PINs exist, pin and clientPin are both null: one open channel.
    if (client.readyState === 1 && clientPin === pin) {
      client.send(message);
      sent++;
    }
  }
  console.log(`▶ ${message} → ${sent} client(s)`);
  res.json({ sound, clients: sent });
}

app.all('/bingbong/:sound', trigger);
app.all('/bingbong/:sound/:pin', trigger);

httpServer.listen(HTTP_PORT, () => console.log(`HTTP server on port ${HTTP_PORT}`));
wsServer.listen(WS_PORT, () => console.log(`WebSocket server on port ${WS_PORT}`));
