import { lazy, Suspense, useEffect, useState } from "react";
import type { MultiLineString } from "geojson";
import type { Point } from "./routing-api";

export type RoutingMapProps = {
  tileKey: string;
  center: Point;
  pin?: Point;
  stops?: readonly Point[];
  baseline?: MultiLineString;
  proposal?: MultiLineString;
  routeError?: string;
  onPin?: (point: Point) => void;
};

const LeafletMap = lazy(() => import("./RoutingLeafletMap"));

export function RoutingMap(props: RoutingMapProps) {
  const [mounted, setMounted] = useState(false);
  useEffect(() => setMounted(true), []);
  return mounted && (
    <Suspense fallback={<p role="status">Загрузка карты…</p>}>
      <LeafletMap {...props} />
    </Suspense>
  );
}
