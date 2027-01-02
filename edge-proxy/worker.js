// Relay in front of the Render API.
//
// Since late December 2026, networks in Egypt can't reach *.onrender.com
// (requests just hang), while Cloudflare's workers.dev addresses still open.
// This Worker forwards every request, including the SignalR WebSocket at
// /hub/notifications, to the Render service and streams the answer back.
//
// UPSTREAM is set in wrangler.toml.

export default {
  async fetch(request, env) {
    const upstream = new URL(env.UPSTREAM);
    const url = new URL(request.url);
    url.protocol = upstream.protocol;
    url.hostname = upstream.hostname;
    url.port = upstream.port;

    const headers = new Headers(request.headers);
    // Render sits behind Cloudflare too, which refuses (403) requests that
    // carry Cloudflare's own headers, so drop them before forwarding
    for (const name of [...headers.keys()]) {
      if (name.startsWith('cf-') || name === 'x-real-ip') headers.delete(name);
    }
    // Tell the API who the real caller is, not this Worker
    const clientIp = request.headers.get('CF-Connecting-IP');
    if (clientIp) headers.set('X-Forwarded-For', clientIp);
    headers.set('X-Forwarded-Proto', 'https');
    headers.set('X-Forwarded-Host', new URL(request.url).host);

    // WebSockets (SignalR): Workers pass the upgrade through when the
    // Upgrade header is kept and the upstream response is returned as is
    const init = {
      method: request.method,
      headers,
      redirect: 'manual',
    };
    if (request.method !== 'GET' && request.method !== 'HEAD') {
      init.body = request.body;
    }

    return fetch(url.toString(), init);
  },
};
