"use client";

import { HubConnectionBuilder, HubConnectionState, LogLevel, type ISubscription } from "@microsoft/signalr";
import { useEffect, useRef, useState } from "react";
import { RoutingMap } from "../../Routing/Web/RoutingMap";
import type { AccessToken, LatestPosition } from "./tracking-api";

type Props = { orderId: string; tileKey: string; accessToken: AccessToken };

export function OrderTrackingMap(props: Props) {
  return <OrderTrackingSession key={props.orderId} {...props} />;
}

function OrderTrackingSession({ orderId, tileKey, accessToken }: Props) {
  const [latest, setLatest] = useState<LatestPosition>();
  const [status, setStatus] = useState("Подключаемся.");
  const token = useRef(accessToken);
  useEffect(() => { token.current = accessToken; }, [accessToken]);

  useEffect(() => {
    let disposed = false;
    let denied = false;
    let retry: ReturnType<typeof setTimeout> | undefined;
    let stream: ISubscription<LatestPosition> | undefined;
    const connection = new HubConnectionBuilder()
      .withUrl("/hubs/tracking", { accessTokenFactory: () => token.current() })
      .configureLogging(LogLevel.None)
      .withAutomaticReconnect([0, 2_000, 5_000, 10_000])
      .build();

    function clear(message: string) {
      if (disposed) return;
      setLatest(undefined);
      setStatus(message);
    }

    function scheduleRetry() {
      if (!disposed && !denied && retry === undefined) {
        retry = setTimeout(() => {
          retry = undefined;
          if (connection.state === HubConnectionState.Connected) {
            subscribe();
          } else if (connection.state === HubConnectionState.Disconnected) {
            void start();
          }
        }, 5_000);
      }
    }

    function endAccess() {
      denied = true;
      clearTimeout(retry);
      clear("Позиция по заказу недоступна.");
      void connection.stop();
    }

    function subscribe() {
      if (disposed || denied) return;
      clearTimeout(retry);
      retry = undefined;
      stream?.dispose();
      clear("Проверяем доступ.");
      stream = connection.stream<LatestPosition>("WatchOrder", orderId).subscribe({
        next: snapshot => {
          if (disposed || denied) return;
          setLatest(snapshot);
          setStatus("Подключено.");
        },
        complete: endAccess,
        error: (error: unknown) => {
          if (disposed || denied) return;
          if (error instanceof Error &&
            (error.message === "NotFound" || error.message.endsWith("HubException: NotFound"))) {
            endAccess();
            return;
          }
          clear("Связь с сервисом прервана. Переподключаемся.");
          scheduleRetry();
        },
      });
    }

    async function start() {
      if (disposed || denied) return;
      try {
        await connection.start();
        subscribe();
      } catch {
        clear("Не удалось подключиться. Повторим попытку.");
        scheduleRetry();
      }
    }

    connection.onreconnecting(() => clear("Переподключаемся."));
    connection.onreconnected(subscribe);
    connection.onclose(() => {
      if (denied) return;
      clear("Связь потеряна. Повторим подключение.");
      scheduleRetry();
    });
    void start();
    return () => {
      disposed = true;
      clearTimeout(retry);
      stream?.dispose();
      void connection.stop();
    };
  }, [orderId]);

  const position = latest?.position;
  return (
    <section aria-label="Положение машины">
      <p role="status">{status}</p>
      {latest && !position && <p>В разрешённом интервале пока нет координат.</p>}
      {position && <>
        <p>Последнее обновление: <time dateTime={position.recordedAt}>
          {new Date(position.recordedAt).toLocaleString("ru-RU")}
        </time></p>
        {latest.isStale && <p role="status">Позиция устарела.</p>}
        <RoutingMap tileKey={tileKey} center={position.location} pin={position.location} />
      </>}
    </section>
  );
}
