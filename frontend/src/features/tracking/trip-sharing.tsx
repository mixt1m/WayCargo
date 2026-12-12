"use client";

import Link from "next/link";
import { useSyncExternalStore } from "react";
import { LocateFixed } from "lucide-react";
import { Button, Card, StatusBadge } from "@/components/ui/primitives";
import { formatClock } from "@/lib/format";
import { sharingStore, startSharing, stopSharing } from "./gps-sharing";

export const useSharing = () => useSyncExternalStore(sharingStore.subscribe, sharingStore.get, sharingStore.getServer);

export function TripSharing({ tripId, hasOrders }: { tripId: string; hasOrders: boolean }) {
  const sharing = useSharing();
  const own = sharing?.tripId === tripId ? sharing : undefined;
  const active = own && own.status !== "stopped";
  return <Card className="panel sharing">
    <div>
      <h2>Местоположение</h2>
      <p>{active
        ? own.sentAt ? `Передаётся. Последняя отправка в ${formatClock(own.sentAt)}.` : "Определяем, где вы. Если браузер спросит разрешение, согласитесь."
        : hasOrders ? "Включите передачу, чтобы отправители видели машину на карте." : "Отправители увидят машину на карте, когда в рейсе появятся заказы."}</p>
      {active && <p className="muted text-small">Не закрывайте эту вкладку и не обновляйте страницу: передача остановится.</p>}
      <div role="status">{own?.problem && <p className={`notice ${active ? "tone-warning" : "tone-danger"}`}>{own.problem}</p>}</div>
    </div>
    {active
      ? <Button variant="secondary" onClick={() => stopSharing(tripId)}>Остановить передачу</Button>
      : <Button onClick={() => startSharing(tripId)}><LocateFixed size={16} aria-hidden />Передавать</Button>}
  </Card>;
}

// Visible on every page of the workspace, so that the driver always knows about the sharing.
export function SharingIndicator() {
  const sharing = useSharing();
  if (!sharing) return null;
  const [tone, label] = sharing.status === "stopped" ? ["danger", "Передача местоположения остановлена"] as const
    : sharing.status === "sending" ? ["success", "Местоположение передаётся"] as const : ["warning", "Местоположение не передаётся"] as const;
  return <Link className="sharing-indicator" href={`/carrier/trips/${sharing.tripId}`}><StatusBadge tone={tone}>{label}</StatusBadge></Link>;
}
