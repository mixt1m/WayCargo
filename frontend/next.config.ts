import type { NextConfig } from "next";

// The browser works with a single origin: Next.js forwards API and SignalR traffic to the backend.
// next build stores the address in the routes manifest, so an image needs the variable at build time.
const api = process.env.WAYCARGO_API_URL ?? "http://localhost:5258";

const config: NextConfig = {
  output: "standalone",
  poweredByHeader: false,
  devIndicators: false,
  agentRules: false,
  rewrites: async () => [
    { source: "/api/v1/:path*", destination: `${api}/api/v1/:path*` },
    { source: "/hubs/:path*", destination: `${api}/hubs/:path*` },
  ],
  // Confirmation links carry one-time tokens, which must not leak through Referer.
  headers: async () => [{
    source: "/:path*",
    headers: [
      { key: "Referrer-Policy", value: "no-referrer" },
      { key: "X-Content-Type-Options", value: "nosniff" },
      { key: "X-Frame-Options", value: "DENY" },
    ],
  }],
  experimental: { agentUpgrade: false },
};

export default config;
