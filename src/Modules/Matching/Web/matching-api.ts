import type { MultiLineString } from "geojson";

export type Job = { id: string; version: string; state: string; reason: string | null;
  processed: number; rejected: Record<string, number> };
type Money = { amount: string; currency: string };
export type Recommendation = { id: string; validUntil: string; revenue: Money; economics: {
  knownExtraCosts: Money; extraProfit: Money | null; missingCosts: string[] }; additionalMeters: string;
  drivingSeconds: string; totalSeconds: string; minimumKg: string; minimumM3: string; warnings: string[] };
export type RecommendationDetail = Recommendation & {
  route: MultiLineString; stops: { kind: string; arrival: string; departure: string; zone: string;
    window: { start: string; end: string } }[] };
type Page = { items: Recommendation[]; nextCursor: string | null };

export function createMatchingApi(request: (path: string, init?: RequestInit) => Promise<Response>) {
  const keys = new Map<string,string>();
  async function send<T>(path: string, init?: RequestInit): Promise<T> {
    const response = await request("/api/v1/" + path, init);
    if (!response.ok) throw new Error((await response.json().catch(() => null))?.code ?? "ProviderUnavailable");
    return response.json();
  }
  async function change(path: string, version?: string) {
    const signature = path + (version ?? "");
    const key = keys.get(signature) ?? crypto.randomUUID();
    keys.set(signature,key);
    const headers: Record<string,string> = { "Idempotency-Key": key };
    if (version) headers["If-Match"] = '"' + version + '"';
    const result = await send<Job>(path,{method:"POST",headers});
    keys.delete(signature);
    return result;
  }
  return {
    start: (tripId: string) => change("trips/" + tripId + "/matching-jobs"),
    change: (job: Job, action: "cancel" | "continue") => change("matching-jobs/" + job.id + "/" + action, job.version),
    status: (id: string, signal?: AbortSignal) => send<Job>("matching-jobs/" + id,{signal}),
    detail: (jobId: string, id: string) => send<RecommendationDetail>("matching-jobs/" + jobId + "/recommendations/" + id),
    page: (id: string, cursor?: string, signal?: AbortSignal) => send<Page>("matching-jobs/" + id +
      "/recommendations?limit=10" + (cursor ? "&cursor=" + encodeURIComponent(cursor) : ""),{signal}),
  };
}
export type MatchingApi = ReturnType<typeof createMatchingApi>;
