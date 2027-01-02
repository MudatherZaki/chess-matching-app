# Edge relay (Cloudflare Worker)

Since late December 2026, networks in Egypt can't reach `*.onrender.com`: requests
hang until they time out, while the same server answers at once from elsewhere.
This Worker gives the API a `workers.dev` address that forwards everything to
Render, including the SignalR WebSocket (`/hub/notifications`).

## Deploy (free plan, no card needed)

Dashboard, no tools needed:

1. Sign in at dash.cloudflare.com, open **Workers & Pages > Create > Create Worker**.
2. Name it `blitzmate-api`, press **Deploy**, then **Edit code**.
3. Replace the code with `worker.js` from this folder, press **Deploy**.
4. **Settings > Variables and Secrets > Add**: `UPSTREAM` = `https://blitzmate-api.onrender.com`.
5. The Worker's address is shown on its page, like `https://blitzmate-api.<your-subdomain>.workers.dev`.

Or from this folder: `npx wrangler login && npx wrangler deploy`.

## After it's deployed

- Open `<worker address>/health` on a phone in Egypt; it should say `healthy`.
- Mobile app: set `BASE_URL` in `src/services/api.ts` to the Worker address.
- Render: set `Storage__PublicBaseUrl` to the Worker address, so new photo
  links use it too.

## Notes

- Cloudflare answers 403 when a forwarded request carries its own `cf-*`
  headers, so the Worker drops them. It passes the caller's IP on in
  `X-Forwarded-For`.
- The free plan allows 100,000 requests a day.
