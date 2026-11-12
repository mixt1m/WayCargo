export type AccessToken = () => Promise<string>;

export type GpsSample = {
  clientSampleId: string;
  recordedAt: string;
  latitude: number;
  longitude: number;
  accuracyMeters: number;
  speedMetersPerSecond: number | null;
  headingDegrees: number | null;
};

export type LatestPosition = {
  position: {
    id: string;
    recordedAt: string;
    location: { latitude: number; longitude: number };
  } | null;
  isStale: boolean;
  staleAfterSeconds: number;
};

export async function uploadSamples(tripId: string, samples: readonly GpsSample[],
  accessToken: AccessToken, signal: AbortSignal): Promise<Response> {
  const token = await accessToken();
  return fetch(`/api/v1/trips/${encodeURIComponent(tripId)}/gps/batches`, {
    method: "POST",
    headers: { Authorization: `Bearer ${token}`, "Content-Type": "application/json" },
    body: JSON.stringify({ samples }),
    signal,
    cache: "no-store",
  });
}
