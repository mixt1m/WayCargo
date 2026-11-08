import { useEffect, useState } from "react";
import { CircleMarker, GeoJSON, MapContainer, TileLayer, Tooltip, useMap, useMapEvents } from "react-leaflet";
import { geoJSON, latLngBounds } from "leaflet";
import type { LatLngTuple } from "leaflet";
import type { MultiLineString } from "geojson";
import type { Point } from "./routing-api";
import type { RoutingMapProps } from "./RoutingMap";
import "leaflet/dist/leaflet.css";

const attribution =
  '<a href="https://www.geoapify.com/">Geoapify</a> | ' +
  '<a href="https://openmaptiles.org/">OpenMapTiles</a> | ' +
  '© <a href="https://www.openstreetmap.org/copyright">OpenStreetMap contributors</a>';

function latLng(point: Point): LatLngTuple {
  return [point.latitude, point.longitude];
}

function RouteLine({ data, color, dashed }: { data: MultiLineString; color: string; dashed?: boolean }) {
  // React Leaflet treats GeoJSON data as immutable on an existing layer.
  const [layer, setLayer] = useState(() => ({ data, revision: 0 }));
  if (layer.data !== data) {
    setLayer({ data, revision: layer.revision + 1 });
  }
  return <GeoJSON key={layer.revision} data={data} style={{ color, dashArray: dashed ? "8 6" : undefined }} />;
}

function MapInteraction({ center, pin, stops, baseline, proposal, onPin }: Omit<RoutingMapProps, "tileKey">) {
  const map = useMap();
  useMapEvents({
    click: event => onPin?.({ latitude: event.latlng.lat, longitude: event.latlng.lng }),
  });

  useEffect(() => {
    const bounds = latLngBounds(stops?.map(latLng) ?? []);
    if (baseline) bounds.extend(geoJSON(baseline).getBounds());
    if (proposal) bounds.extend(geoJSON(proposal).getBounds());
    if (pin) bounds.extend(latLng(pin));
    if (bounds.isValid()) {
      map.fitBounds(bounds, { padding: [24, 24], maxZoom: 15 });
    } else {
      map.setView(latLng(center), 6);
    }
  }, [map, center, pin, stops, baseline, proposal]);

  return null;
}

function GeoapifyTiles({ tileKey }: { tileKey: string }) {
  const [tileError, setTileError] = useState(false);
  return (
    <>
      {tileKey && <TileLayer
        url={`https://maps.geoapify.com/v1/tile/osm-bright/{z}/{x}/{y}.png?apiKey=${encodeURIComponent(tileKey)}`}
        attribution={attribution}
        maxZoom={20}
        eventHandlers={{ tileerror: () => setTileError(true) }}
      />}
      {(!tileKey || tileError) && (
        <div role="status" style={{ position: "absolute", top: 8, right: 8, zIndex: 1000, background: "white" }}>
          Подложка карты недоступна
        </div>
      )}
    </>
  );
}

export default function RoutingLeafletMap(props: RoutingMapProps) {
  const { tileKey, center, pin, stops, baseline, proposal, routeError } = props;

  return (
    <>
      <MapContainer center={latLng(center)} zoom={6} style={{ height: 360 }} aria-label="Карта маршрута">
        <GeoapifyTiles key={tileKey} tileKey={tileKey} />
        {baseline && <RouteLine data={baseline} color="#15579a" />}
        {proposal && <RouteLine data={proposal} color="#813f9d" dashed />}
        {stops?.map((stop, index) => (
          <CircleMarker key={index} center={latLng(stop)} radius={8}>
            <Tooltip permanent direction="top">{index + 1}</Tooltip>
          </CircleMarker>
        ))}
        {pin && <CircleMarker center={latLng(pin)} radius={9} pathOptions={{ color: "#b33620", fillOpacity: 0.6 }} />}
        <MapInteraction {...props} />
      </MapContainer>
      {baseline && proposal && <p>Синяя линия — текущий маршрут. Пунктир — предложенный.</p>}
      {routeError && <p role="status">{routeError}</p>}
    </>
  );
}
