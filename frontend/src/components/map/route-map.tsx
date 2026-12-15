"use client";

import dynamic from "next/dynamic";
import type { Point } from "@/lib/place";

export type RouteMapProps = {
  label: string;
  // Callers keep the arrays stable: a new array makes the map fit the route again.
  stops?: readonly Point[];
  namedStop?: { index: number; label: string };
  lines?: readonly (readonly Point[])[];
  emptyLeg?: boolean;
  // A suggested change of the route, drawn over the current one.
  proposal?: readonly (readonly Point[])[];
  proposedFinish?: Point;
  cargoStops?: readonly { kind: string; location: Point }[];
  completed?: number;
  pin?: Point;
  // A moving truck. The map follows it only while it is in view.
  truck?: Point;
  truckStale?: boolean;
  onPick?: (point: Point) => void;
};

// Leaflet needs the browser, so its code and styles load only together with a visible map.
export const RouteMap = dynamic(() => import("./leaflet-map"), { ssr: false, loading: () => <div className="map" /> });
