"use client";

import { useEffect, useRef, useState } from "react";
import { uploadSamples, type AccessToken, type GpsSample } from "./tracking-api";

const intervalMs = 10_000;
const maxBuffer = 300;
const maxBatch = 100;

type Props = { tripId: string; active: boolean; accessToken: AccessToken };

export function DriverTracking(props: Props) {
  return <DriverSession key={`${props.tripId}:${props.active}`} {...props} />;
}

function DriverSession({ tripId, active, accessToken }: Props) {
  const [enabled, setEnabled] = useState(false);
  const [status, setStatus] = useState("");
  const [queued, setQueued] = useState(0);
  const [lastSent, setLastSent] = useState<string>();
  const token = useRef(accessToken);
  useEffect(() => { token.current = accessToken; }, [accessToken]);

  useEffect(() => {
    if (!active || !enabled) return;
    if (!window.isSecureContext || !navigator.geolocation) {
      setStatus("Геолокация недоступна. Откройте страницу в защищённом соединении.");
      setEnabled(false);
      return;
    }

    const controller = new AbortController();
    const queue: GpsSample[] = [];
    let pending: GpsSample | undefined;
    let sending = false;
    let resumeAt = 0;

    function stop(message: string) {
      if (controller.signal.aborted) return;
      controller.abort();
      setStatus(message);
      setEnabled(false);
    }

    const watch = navigator.geolocation.watchPosition(({ coords, timestamp }) => {
      if (controller.signal.aborted) return;
      pending = {
        clientSampleId: crypto.randomUUID(),
        recordedAt: new Date(timestamp).toISOString(),
        latitude: coords.latitude,
        longitude: coords.longitude,
        accuracyMeters: coords.accuracy,
        speedMetersPerSecond: coords.speed,
        headingDegrees: Number.isFinite(coords.heading) ? coords.heading : null,
      };
    }, error => {
      if (controller.signal.aborted) return;
      if (error.code === error.PERMISSION_DENIED) {
        stop("Доступ к геолокации отклонён. Разрешите его в браузере и включите передачу снова.");
      } else {
        setStatus("Браузер пока не получил позицию. Ожидаем координаты.");
      }
    }, { enableHighAccuracy: true, maximumAge: 0, timeout: 15_000 });

    async function flush() {
      if (sending || !queue.length || controller.signal.aborted || Date.now() < resumeAt) return;
      if (!navigator.onLine) {
        setStatus("Нет соединения. Координаты ожидают отправки.");
        return;
      }
      sending = true;
      const batch = queue.splice(0, maxBatch);
      setQueued(queue.length + batch.length);
      let acknowledged = false;
      try {
        const response = await uploadSamples(tripId, batch, () => token.current(), controller.signal);
        if (controller.signal.aborted) return;
        if (response.ok) {
          acknowledged = true;
          setLastSent(new Date().toISOString());
          setStatus("Координаты передаются.");
        } else if (response.status === 401 || response.status === 403 || response.status === 404 || response.status === 409) {
          stop("Передача остановлена. Проверьте сессию и состояние рейса.");
        } else if (response.status === 429 || response.status >= 500) {
          const retryAfter = Number(response.headers.get("Retry-After"));
          resumeAt = Date.now() + Math.max(intervalMs, (Number.isFinite(retryAfter) ? retryAfter : 0) * 1000);
          setStatus("Сервис временно недоступен. Повторим отправку.");
        } else {
          stop("Сервер отклонил координаты. Проверьте дату и время устройства и включите передачу снова.");
        }
      } catch {
        if (!controller.signal.aborted) setStatus("Не удалось отправить координаты. Повторим отправку.");
      } finally {
        sending = false;
        if (!controller.signal.aborted) {
          if (!acknowledged) queue.unshift(...batch);
          if (queue.length > maxBuffer) queue.splice(0, queue.length - maxBuffer);
          setQueued(queue.length);
        }
      }
    }

    const tick = window.setInterval(() => {
      if (pending) {
        queue.push(pending);
        pending = undefined;
        const capacity = sending ? maxBuffer - maxBatch : maxBuffer;
        if (queue.length > capacity) queue.shift();
        setQueued(queue.length);
      }
      void flush();
    }, intervalMs);
    const online = () => { void flush(); };
    window.addEventListener("online", online);
    return () => {
      controller.abort();
      navigator.geolocation.clearWatch(watch);
      window.clearInterval(tick);
      window.removeEventListener("online", online);
    };
  }, [active, enabled, tripId]);

  function toggle() {
    setQueued(0);
    setStatus(enabled ? "Передача выключена." : "Ожидаем разрешение и координаты.");
    setEnabled(!enabled);
  }

  return (
    <section aria-label="Передача геолокации">
      <button type="button" disabled={!active} onClick={toggle}>
        {enabled ? "Остановить передачу" : "Передавать геолокацию"}
      </button>
      <p role="status">{active ? status : "Передача доступна во время активного рейса."}</p>
      {enabled && queued > 0 && <p>Точек в очереди: {queued}</p>}
      {lastSent && <p>Последняя отправка: <time dateTime={lastSent}>{new Date(lastSent).toLocaleTimeString("ru-RU")}</time></p>}
    </section>
  );
}
