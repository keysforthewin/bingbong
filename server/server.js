require('dotenv').config();
const express = require('express');
const http = require('http');
const { WebSocketServer } = require('ws');

const HTTP_PORT = process.env.HTTP_PORT || 3000;
const WS_PORT = process.env.WS_PORT || 8080;
const PIN = process.env.PIN;

if (!PIN) {
  console.warn('WARNING: No PIN set in .env — WebSocket is open to anyone.');
}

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
    if (!PIN) return done(true);
    const params = new URL(info.req.url, 'ws://base').searchParams;
    if (params.get('pin') === PIN) return done(true);
    console.log('Rejected connection: wrong or missing PIN');
    done(false, 401, 'Unauthorized');
  },
});

const clients = new Set();

wss.on('connection', (ws) => {
  clients.add(ws);
  console.log(`WebSocket client connected (total: ${clients.size})`);
  ws.on('close', () => {
    clients.delete(ws);
    console.log(`Client disconnected (total: ${clients.size})`);
  });
  ws.on('error', () => clients.delete(ws));
});

app.all('/bingbong/:sound', (req, res) => {
  const sound = req.params.sound;
  const message = `Play ${sound}`;
  let sent = 0;
  for (const client of clients) {
    if (client.readyState === 1) {
      client.send(message);
      sent++;
    }
  }
  console.log(`▶ ${message} → ${sent} client(s)`);
  res.json({ sound, clients: sent });
});

httpServer.listen(HTTP_PORT, () => console.log(`HTTP server on port ${HTTP_PORT}`));
wsServer.listen(WS_PORT, () => console.log(`WebSocket server on port ${WS_PORT}`));
