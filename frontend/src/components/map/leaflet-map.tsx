"use client";

import { useEffect, useState } from "react";
import { divIcon, latLngBounds, type LatLngTuple } from "leaflet";
import { AttributionControl, CircleMarker, MapContainer, Marker, Polyline, TileLayer, useMap, useMapEvents, ZoomControl } from "react-leaflet";
import type { Point } from "@/lib/place";
import type { RouteMapProps } from "./route-map";
import "leaflet/dist/leaflet.css";

const attribution = '<a href="https://www.geoapify.com/">Geoapify</a> | <a href="https://openmaptiles.org/">OpenMapTiles</a> | ' +
  '© <a href="https://www.openstreetmap.org/copyright">OpenStreetMap contributors</a>';
const moscow: LatLngTuple = [55.7558, 37.6173];
const latLng = ({ latitude, longitude }: Point): LatLngTuple => [latitude, longitude];

let tilesKey: Promise<string | null> | undefined;
function loadTilesKey() {
  tilesKey ??= fetch("/runtime-config").then(async response => {
    if (!response.ok) throw new Error(`HTTP ${response.status}`);
    return ((await response.json()) as { tilesKey: string | null }).tilesKey;
  }).catch(() => {
    tilesKey = undefined;
    return null;
  });
  return tilesKey;
}

function View({ stops, lines, proposal, pin, onPick }: RouteMapProps) {
  const map = useMap();
  useMapEvents({
    click: event => {
      const { lat, lng } = event.latlng.wrap();
      onPick?.({ latitude: Number(lat.toFixed(6)), longitude: Number(lng.toFixed(6)) });
    },
  });
  useEffect(() => {
    const bounds = latLngBounds([...stops ?? [], ...lines?.flat() ?? [], ...proposal?.flat() ?? []].map(latLng));
    if (bounds.isValid()) map.fitBounds(bounds, { padding: [32, 32], maxZoom: 14 });
  }, [map, stops, lines, proposal]);
  const [latitude, longitude] = [pin?.latitude, pin?.longitude];
  useEffect(() => {
    if (latitude === undefined || longitude === undefined || map.getBounds().contains([latitude, longitude])) return;
    map.setView([latitude, longitude], Math.max(map.getZoom(), 12));
  }, [map, latitude, longitude]);
  return null;
}

export default function LeafletMap(props: RouteMapProps) {
  const { label, stops, lines, proposal, completed = 0, pin, onPick } = props;
  const [key, setKey] = useState<string | null>();
  const [failed, setFailed] = useState(false);
  useEffect(() => {
    let current = true;
    void loadTilesKey().then(value => { if (current) setKey(value); });
    return () => { current = false; };
  }, []);

  return <div className={`map ${onPick ? "picking" : ""}`} role="region" aria-label={label}>
    {/* Leaflet fails when a map is removed in the middle of a zoom animation. */}
    <MapContainer zoomAnimation={false} center={pin ? latLng(pin) : moscow} zoom={pin ? 12 : 5} scrollWheelZoom={false} zoomControl={false} attributionControl={false}>
      <ZoomControl zoomInTitle="Приблизить" zoomOutTitle="Отдалить" />
      <AttributionControl prefix="Leaflet" />
      {/* The site sends no Referer, but the public key is restricted by it. */}
      {key && <TileLayer url={`https://maps.geoapify.com/v1/tile/osm-bright/{z}/{x}/{y}.png?apiKey=${encodeURIComponent(key)}`}
        attribution={attribution} maxZoom={20} referrerPolicy="origin" eventHandlers={{ tileerror: () => setFailed(true) }} />}
      {/* Leaflet reads a path class only when it creates the path, so the key changes with it. */}
      {lines?.map((line, index) => {
        const name = index < completed - 1 ? "map-line done" : "map-line";
        return <Polyline key={`${index} ${name}`} className={name} positions={line.map(latLng)} interactive={false} />;
      })}
      {proposal?.map((line, index) => <Polyline key={`proposal ${index}`} className="map-line proposal" positions={line.map(latLng)} interactive={false} />)}
      {stops?.map((stop, index) => <Marker key={index} position={latLng(stop)} interactive={false} keyboard={false}
        icon={divIcon({ className: index < completed ? "map-stop done" : "map-stop", html: String(index + 1), iconSize: [26, 26] })} />)}
      {pin && <CircleMarker center={latLng(pin)} radius={9} interactive={false} className="map-pin" />}
      <View {...props} />
    </MapContainer>
    {(key === null || failed) && <p className="map-status" role="status">Подложка карты недоступна</p>}
  </div>;
}
