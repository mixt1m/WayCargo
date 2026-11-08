export type Point = { latitude: number; longitude: number };

export type GeocodeCandidate = {
  point: Point;
  label: string;
  countryCode: string | null;
  region: string | null;
  kind: string | null;
  confidence: number | null;
  timeZoneId: string | null;
  providerPlaceId: string | null;
};

export function createRoutingApi(request: (path: string, init?: RequestInit) => Promise<Response>) {
  async function get<T>(
    operation: string, query: Record<string, string>, signal: AbortSignal, noContent?: () => T,
  ): Promise<T> {
    const response = await request(`/api/v1/geo/${operation}?${new URLSearchParams(query)}`, { signal });
    if (!response.ok) {
      const problem = await response.json().catch(() => undefined);
      throw new Error(problem?.code ?? "ProviderUnavailable");
    }
    return response.status === 204 && noContent ? noContent() : response.json();
  }

  return {
    suggest: (text: string, signal: AbortSignal) =>
      get<GeocodeCandidate[]>("suggestions", { text }, signal),
    search: (text: string, signal: AbortSignal) =>
      get<GeocodeCandidate[]>("search", { text }, signal),
    reverse: (point: Point, signal: AbortSignal) =>
      get<GeocodeCandidate | null>("reverse", {
        lat: String(point.latitude), lon: String(point.longitude),
      }, signal, () => null),
  };
}

export type RoutingApi = ReturnType<typeof createRoutingApi>;
