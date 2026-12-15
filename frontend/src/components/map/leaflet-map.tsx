"use client";

import { useEffect, useRef, useState } from "react";
import { bounds, divIcon, DomEvent, latLngBounds, tileLayer, type LatLngTuple, type TileEvent, type TileLayer } from "leaflet";
import { AttributionControl, CircleMarker, MapContainer, Marker, Polyline, Tooltip, useMap, useMapEvents, ZoomControl } from "react-leaflet";
import type { Point } from "@/lib/place";
import type { RouteMapProps } from "./route-map";
import "leaflet/dist/leaflet.css";

const dataAttribution = '<a href="https://www.geoapify.com/">Geoapify</a> | ' +
  '© <a href="https://www.openstreetmap.org/copyright">OpenStreetMap contributors</a>';
const tilesAttribution = '<a href="https://openmaptiles.org/">OpenMapTiles</a>';
const moscow: LatLngTuple = [55.7558, 37.6173];
const latLng = ({ latitude, longitude }: Point): LatLngTuple => [latitude, longitude];

const truckIcon = '<svg viewBox="0 0 24 24" width="20" height="20" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">' +
  '<path d="M14 18V6a2 2 0 0 0-2-2H4a2 2 0 0 0-2 2v11a1 1 0 0 0 1 1h2M15 18H9M19 18h2a1 1 0 0 0 1-1v-3.65a1 1 0 0 0-.22-.62l-3.48-4.35A1 1 0 0 0 17.52 8H14"/>' +
  '<circle cx="17" cy="18" r="2"/><circle cx="7" cy="18" r="2"/></svg>';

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

function View({ stops, lines, proposal, cargoStops, pin, truck, onPick }: RouteMapProps) {
  const map = useMap();
  useMapEvents({
    click: event => {
      const { lat, lng } = event.latlng.wrap();
      onPick?.({ latitude: Number(lat.toFixed(6)), longitude: Number(lng.toFixed(6)) });
    },
  });
  useEffect(() => {
    const bounds = latLngBounds([
      ...stops ?? [], ...lines?.flat() ?? [], ...proposal?.flat() ?? [], ...cargoStops?.map(stop => stop.location) ?? [],
    ].map(latLng));
    if (!bounds.isValid()) return;
    const fit = () => { map.fitBounds(bounds, { padding: [32, 32], maxZoom: 14 }); };
    fit();
    if (proposal) {
      map.on("resize", fit);
      return () => { map.off("resize", fit); };
    }
  }, [map, stops, lines, proposal, cargoStops]);
  const [latitude, longitude] = [pin?.latitude, pin?.longitude];
  useEffect(() => {
    if (latitude === undefined || longitude === undefined || map.getBounds().contains([latitude, longitude])) return;
    map.setView([latitude, longitude], Math.max(map.getZoom(), 12));
  }, [map, latitude, longitude]);
  const [truckLatitude, truckLongitude] = [truck?.latitude, truck?.longitude];
  const followed = useRef<LatLngTuple>(undefined);
  useEffect(() => {
    if (truckLatitude === undefined || truckLongitude === undefined) return;
    const next: LatLngTuple = [truckLatitude, truckLongitude];
    const view = map.getBounds();
    if (!view.contains(next)) {
      if (!followed.current) map.fitBounds(view.extend(next), { padding: [32, 32] });
      else if (view.contains(followed.current)) map.panTo(next);
    }
    followed.current = next;
  }, [map, truckLatitude, truckLongitude]);
  return null;
}

function MapTiles({ tilesKey }: { tilesKey: string }) {
  const map = useMap();
  const layer = useRef<TileLayer>(null);
  const [status, setStatus] = useState<"partial" | "unavailable">();
  useEffect(() => {
    // The tile key is origin-restricted even though the site sends no Referer elsewhere.
    const tiles = tileLayer(`https://maps.geoapify.com/v1/tile/osm-bright/{z}/{x}/{y}.png?apiKey=${encodeURIComponent(tilesKey)}`,
      { attribution: tilesAttribution, maxZoom: 20, referrerPolicy: "origin" });
    const visibleTiles = new Map<HTMLElement, { coords: TileEvent["coords"]; state: "pending" | "ready" | "failed" }>();
    let frame = 0;
    const update = () => {
      cancelAnimationFrame(frame);
      frame = requestAnimationFrame(() => {
        const zoom = Math.round(map.getZoom());
        const viewport = map.getPixelBounds();
        const size = tiles.getTileSize();
        const states = [...visibleTiles.values()].filter(({ coords }) => {
          const topLeft = coords.scaleBy(size);
          return coords.z === zoom && viewport.overlaps(bounds(topLeft, topLeft.add(size)));
        }).map(tile => tile.state);
        const failed = states.includes("failed");
        setStatus(failed && states.includes("ready") ? "partial"
          : failed && states.every(state => state === "failed") ? "unavailable" : undefined);
      });
    };
    const track = (state: "pending" | "ready" | "failed") => ({ tile, coords }: TileEvent) => {
      visibleTiles.set(tile, { coords, state });
      update();
    };
    const remove = ({ tile }: TileEvent) => { visibleTiles.delete(tile); update(); };
    const events = {
      tileloadstart: track("pending"), tileload: track("ready"), tileerror: track("failed"),
      tileunload: remove, tileabort: remove,
    };
    tiles.on(events).addTo(map);
    layer.current = tiles;
    const retry = () => tiles.redraw();
    map.on("moveend zoomend resize", update);
    window.addEventListener("online", retry);
    return () => {
      map.off("moveend zoomend resize", update);
      window.removeEventListener("online", retry);
      tiles.off(events).remove();
      cancelAnimationFrame(frame);
      layer.current = null;
    };
  }, [map, tilesKey]);
  return status ? <div className="map-status" ref={node => { if (node) DomEvent.disableClickPropagation(node); }}>
    <span role="status">{status === "partial" ? "Часть подложки карты не загрузилась" : "Подложка карты недоступна"}</span>{" "}
    <button className="link-button" type="button" onClick={() => layer.current?.redraw()}>Обновить подложку</button>
  </div> : null;
}

export default function LeafletMap(props: RouteMapProps) {
  const { label, stops, namedStop, lines, proposal, cargoStops, proposedFinish, completed = 0, emptyLeg, pin, truck, truckStale, onPick } = props;
  const [key, setKey] = useState<string | null>();
  useEffect(() => {
    let current = true;
    void loadTilesKey().then(value => { if (current) setKey(value); });
    return () => { current = false; };
  }, []);
  const providerAttribution = key || lines?.length || proposal?.length ? dataAttribution : undefined;

  return <div className={`map ${onPick ? "picking" : ""}`} role="region" aria-label={label}>
    {/* Leaflet fails when a map is removed in the middle of a zoom animation. */}
    <MapContainer zoomAnimation={false} center={pin ? latLng(pin) : moscow} zoom={pin ? 12 : 5} scrollWheelZoom={false} zoomControl={false} attributionControl={false}>
      <ZoomControl zoomInTitle="Приблизить" zoomOutTitle="Отдалить" />
      <AttributionControl key={providerAttribution} prefix={providerAttribution ? `Leaflet | ${providerAttribution}` : "Leaflet"} />
      {key && <MapTiles tilesKey={key} />}
      {/* Leaflet reads a path class only when it creates the path, so the key changes with it. */}
      {lines?.map((line, index) => {
        const name = index === 0 && emptyLeg ? "map-line empty-leg" : index < completed - 1 ? "map-line done" : "map-line";
        return <Polyline key={`${index} ${name}`} className={name} positions={line.map(latLng)} interactive={false} />;
      })}
      {proposal?.map((line, index) => <Polyline key={`proposal ${index}`} className="map-line proposal" positions={line.map(latLng)} interactive={false} />)}
      {stops?.map((stop, index) => {
        const name = namedStop?.index === index ? namedStop.label : undefined;
        const className = `map-stop${index < completed ? " done" : ""}${name ? " named-stop" : ""}`;
        return <Marker key={`${index} ${name ?? ""}`} position={latLng(stop)} interactive={!!name} keyboard={!!name} title={name}
          icon={divIcon({ className, html: String(index + 1), iconSize: [26, 26] })}>
          {name && <Tooltip direction="top">{name}</Tooltip>}
        </Marker>;
      })}
      {cargoStops?.map(({ location, kind }) => <Marker key={kind} position={latLng(location)} interactive={false} keyboard={false}
        title={kind === "Pickup" ? "Новая погрузка" : "Новая выгрузка"} zIndexOffset={100}
        icon={divIcon({ className: "map-stop cargo-stop", html: kind === "Pickup" ? "П" : "В", iconSize: [26, 26] })} />)}
      {proposedFinish && <Marker position={latLng(proposedFinish)} interactive={false} keyboard={false}
        title="Предлагаемый финиш" zIndexOffset={110}
        icon={divIcon({ className: "map-stop cargo-stop", html: "Ф", iconSize: [26, 26], iconAnchor: [13, 35] })} />}
      {pin && <CircleMarker center={latLng(pin)} radius={9} interactive={false} className="map-pin" />}
      {truck && <Marker position={latLng(truck)} interactive={false} keyboard={false} zIndexOffset={1000}
        icon={divIcon({ className: truckStale ? "map-truck stale" : "map-truck", html: truckIcon, iconSize: [36, 36] })} />}
      <View {...props} />
    </MapContainer>
    {key === null && <p className="map-status" role="status">Подложка карты недоступна</p>}
  </div>;
}
