"use client";

import Link from "next/link";
import { useCallback, useState } from "react";
import { ArrowLeft, Pencil } from "lucide-react";
import { commandHeaders, readApiResponse } from "@/api/client";
import { errorMessage, isStale } from "@/api/errors";
import { useCommandKey } from "@/api/use-command-key";
import { useResource } from "@/api/use-resource";
import { PageHeader } from "@/components/layout/app-shell";
import { ConfirmDialog } from "@/components/ui/interactive";
import { Button, Card, ErrorState, Spinner, StatusBadge, Table } from "@/components/ui/primitives";
import { loadDocuments } from "@/features/documents/document-api";
import { currentDocument } from "@/features/documents/document-model";
import { DocumentSlot } from "@/features/documents/document-slot";
import { formatCelsius, formatDecimal } from "@/lib/format";
import { api } from "@/session/session";
import { loadVehicle, vehicleFailure, type LoadedVehicle } from "./fleet-api";
import { ReadyBadge } from "./fleet-list";
import { TruckFigure } from "./truck-figure";
import { bodyLabel, bodyVolume, formatSize, vehicleGaps, vehicleTitle, type Vehicle } from "./vehicle-model";

export function VehicleView({ id }: { id: string }) {
  const { data, failure, reload, replace } = useResource(useCallback((signal: AbortSignal) => loadVehicle(id, signal), [id]));
  const back = <Link className="back-link" href="/carrier/fleet"><ArrowLeft size={16} aria-hidden />Мои автомобили</Link>;
  if (failure) return <>{back}<Card><ErrorState title="Автомобиль не загрузился"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card></>;
  if (!data) return <>{back}<Card className="panel"><Spinner /></Card></>;

  const { vehicle, eligible } = data;
  const { interior, exterior, door, operatingRange } = vehicle;
  return <>
    {back}
    <PageHeader title={vehicleTitle(vehicle)}>{vehicle.active && <div className="header-actions">
      <Deactivate loaded={data} onChange={replace} />
      <Link className="button primary" href={`/carrier/fleet/${id}/edit`}><Pencil size={16} aria-hidden />Изменить</Link>
    </div>}</PageHeader>
    <div className="cargo-layout">
      <div className="stack">
        {vehicle.active && <Gaps vehicle={vehicle} />}
        <Card className="panel"><h2>Кузов</h2><dl className="details">
          <div><dt>Тип</dt><dd>{bodyLabel(vehicle)}</dd></div>
          <div><dt>Грузовой отсек</dt><dd>{interior ? `${formatSize(interior)}, ${bodyVolume(interior)} м³` : "не указан"}</dd></div>
          <div><dt>Задний проём</dt><dd>{door ? `${door.widthMm} × ${door.heightMm} мм` : "не указан"}</dd></div>
          {door && (door.leftMm > 0 || door.bottomMm > 0) && <div><dt>Отступ проёма</dt><dd>слева {door.leftMm} мм, снизу {door.bottomMm} мм</dd></div>}
          <div><dt>Внешние габариты</dt><dd>{exterior ? formatSize(exterior) : "не указаны"}</dd></div>
          <div><dt>Температура</dt><dd>{operatingRange
            ? `от ${formatCelsius(operatingRange.minCelsius)} до ${formatCelsius(operatingRange.maxCelsius)} °C` : "не указана"}</dd></div>
          {vehicle.tags.length > 0 && <div><dt>Свойства</dt><dd>{vehicle.tags.join(", ")}</dd></div>}
        </dl></Card>
        {vehicle.active && <VehicleDocuments loaded={data} onChange={replace} />}
        {vehicle.supports.length > 0 && <Card className="panel"><h2>Оси</h2><Table label="Нагрузка на оси">
          <thead><tr><th scope="col">От передней стенки отсека</th><th scope="col">Пустая машина</th><th scope="col">Предел</th></tr></thead>
          <tbody>{vehicle.supports.map(axle => <tr key={axle.xmm}><td>{axle.xmm} мм</td>
            <td>{formatDecimal(axle.tareReactionKg)} кг</td><td>{formatDecimal(axle.maxReactionKg)} кг</td></tr>)}</tbody>
        </Table></Card>}
      </div>
      <Card className="panel summary">
        <ReadyBadge vehicle={vehicle} />
        <TruckFigure />
        <dl className="details">
          <div><dt>Грузоподъёмность</dt><dd>{formatDecimal(vehicle.maxPayloadKg)} кг</dd></div>
          <div><dt>Полная масса</dt><dd>{formatDecimal(vehicle.maxGrossKg)} кг</dd></div>
          <div><dt>Пустая машина</dt><dd>{vehicle.tareKg ? `${formatDecimal(vehicle.tareKg)} кг` : "не указано"}</dd></div>
          <div><dt>Допуск</dt><dd><StatusBadge tone={eligible ? "success" : "warning"}>{eligible ? "Подтверждён" : "Нет"}</StatusBadge></dd></div>
        </dl>
      </Card>
    </div>
  </>;
}

function VehicleDocuments({ loaded, onChange }: { loaded: LoadedVehicle; onChange: (loaded: LoadedVehicle) => void }) {
  const { id, driverId } = loaded.vehicle;
  const { data, failure, reload, replace } = useResource(loadDocuments);
  // A new file cancels the admission of the vehicle, so both are read again.
  const refresh = async () => {
    try {
      const [documents, vehicle] = await Promise.all([loadDocuments(), loadVehicle(id)]);
      replace(documents);
      onChange(vehicle);
    } catch {
      reload();
    }
  };
  return <Card className="panel"><h2>Документы для допуска</h2>
    {!loaded.eligible && <p>Чтобы строить маршруты и брать грузы, нужны оба одобренных документа. Их проверяет администратор.</p>}
    {failure ? <ErrorState title="Документы не загрузились"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState>
      : !data ? <Spinner />
      : <div className="document-slots">
        <DocumentSlot purpose="VehicleDocument" subjectId={id} document={currentDocument(data, "VehicleDocument", id)} onUploaded={refresh} />
        <DocumentSlot purpose="DriverLicense" subjectId={driverId} document={currentDocument(data, "DriverLicense", driverId)} onUploaded={refresh} />
      </div>}
  </Card>;
}

function Gaps({ vehicle }: { vehicle: Vehicle }) {
  const { route, load } = vehicleGaps(vehicle);
  if (!route.length && !load.length) return null;
  return <div className="notice tone-warning" role="note">
    {route.length > 0 && <p>Маршрут для этой машины не построится. Нужно: {route.join(", ")}.</p>}
    {load.length > 0 && <p>Размещение грузов не рассчитается. Нужно: {load.join(", ")}.</p>}
  </div>;
}

function Deactivate({ loaded: { vehicle, etag }, onChange }: { loaded: LoadedVehicle; onChange: (loaded: LoadedVehicle) => void }) {
  const commandKey = useCommandKey();
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string>();
  async function confirm() {
    setBusy(true);
    setFailure(undefined);
    try {
      const response = readApiResponse(await api.POST("/api/v1/vehicles/{id}/deactivate", {
        params: { path: { id: vehicle.id }, header: { ...commandHeaders(commandKey(etag)), "If-Match": etag } },
      }));
      onChange({ vehicle: response.data!, eligible: false, etag: response.etag! });
    } catch (error) {
      setBusy(false);
      if (!isStale(error)) {
        setFailure(vehicleFailure(error));
        return;
      }
      try {
        onChange(await loadVehicle(vehicle.id));
        setFailure("Автомобиль изменили в другом окне. Показаны новые данные, проверьте их и повторите.");
      } catch (reload) {
        setFailure(errorMessage(reload));
      }
    }
  }
  return <ConfirmDialog trigger={<Button variant="secondary">Отключить</Button>} title="Отключить автомобиль?"
    description="Его нельзя будет выбрать для новых рейсов. Включить обратно не получится, только добавить заново."
    confirmLabel="Отключить" cancelLabel="Не отключать" busy={busy} error={failure} onConfirm={() => void confirm()} />;
}
