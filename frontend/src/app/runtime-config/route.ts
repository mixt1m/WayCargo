export const dynamic = "force-dynamic";

export function GET() {
  return Response.json(
    { tilesKey: process.env.GEOAPIFY_TILES_KEY || null },
    { headers: { "Cache-Control": "no-store" } },
  );
}
