"use client";

import Link from "next/link";
import { useState } from "react";
import { useResource } from "@/api/use-resource";
import { Button, Card, CursorPagination, ErrorState, Spinner, StatusBadge, Table } from "@/components/ui/primitives";
import { loadVehicles } from "@/features/fleet/fleet-api";
import { vehicleTitle, type Vehicle } from "@/features/fleet/vehicle-model";
import { useSession } from "@/session/use-session";
import { loadDocuments } from "./document-api";
import { currentDocument, documentFile, documentStatus, purposes, type DocumentDetails } from "./document-model";
import { DocumentSlot } from "./document-slot";
import { DownloadButton } from "./download-button";

const PAGE_SIZE = 20;

async function load(signal?: AbortSignal) {
  const [documents, vehicles] = await Promise.all([loadDocuments(signal), loadVehicles(signal)]);
  return { documents, vehicles };
}

export function DocumentsView() {
  const driverId = useSession().profile?.id;
  const { data, failure, reload, replace } = useResource(load);
  if (failure) return <Card><ErrorState title="Документы не загрузились"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>;
  if (!data || !driverId) return <Card className="panel"><Spinner /></Card>;

  const { documents, vehicles } = data;
  const active = vehicles.filter(vehicle => vehicle.active);
  const license = currentDocument(documents, "DriverLicense", driverId);
  const papers = active.map(vehicle => ({ vehicle, document: currentDocument(documents, "VehicleDocument", vehicle.id) }));
  const shown = new Set([license, ...papers.map(({ document }) => document)].map(document => document?.id));
  const others = documents.filter(document => !shown.has(document.id));
  const refresh = async () => {
    try {
      replace(await load());
    } catch {
      reload();
    }
  };

  return <div className="stack">
    <Card className="panel">
      <h2>Допуск к рейсам</h2>
      <p>Чтобы строить маршруты и брать грузы, нужны одобренные удостоверение и документ на машину. Файлы проверяет администратор.</p>
      <div className="document-slots">
        <DocumentSlot purpose="DriverLicense" subjectId={driverId} document={license} onUploaded={refresh} />
        {papers.map(({ vehicle, document }) => <DocumentSlot key={vehicle.id} purpose="VehicleDocument" subjectId={vehicle.id} document={document} onUploaded={refresh}
          title={<>Документ на машину <Link href={`/carrier/fleet/${vehicle.id}`}>{vehicleTitle(vehicle)}</Link></>} />)}
      </div>
      {!active.length && <p className="muted text-small">Документ на машину можно загрузить после того, как вы <Link href="/carrier/fleet/new">добавите автомобиль</Link>.</p>}
    </Card>
    {others.length > 0 && <OtherDocuments items={others} vehicles={vehicles} />}
  </div>;
}

function OtherDocuments({ items, vehicles }: { items: DocumentDetails[]; vehicles: Vehicle[] }) {
  const [page, setPage] = useState(0);
  const last = Math.ceil(items.length / PAGE_SIZE) - 1;
  const subject = ({ purpose, subjectId }: DocumentDetails) => {
    const vehicle = purpose === "VehicleDocument" && vehicles.find(item => item.id === subjectId);
    return vehicle ? <Link href={`/carrier/fleet/${subjectId}`}>{vehicleTitle(vehicle)}</Link>
      : purpose === "DeliveryEvidence" ? <Link href={`/carrier/orders/${subjectId}`}>Открыть заказ</Link> : "—";
  };
  return <Card className="panel"><h2>Другие файлы</h2>
    <Table label="Другие файлы">
      <thead><tr><th scope="col">Файл</th><th scope="col">К чему относится</th><th scope="col">Статус</th><th scope="col">Действие</th></tr></thead>
      <tbody>{items.slice(page * PAGE_SIZE, (page + 1) * PAGE_SIZE).map(item => {
        const { label, tone } = documentStatus(item);
        return <tr key={item.id}>
          <th scope="row">{purposes[item.purpose]}<small>{documentFile(item)}</small></th>
          <td>{subject(item)}</td>
          <td><StatusBadge tone={tone}>{label}</StatusBadge></td>
          <td><DownloadButton id={item.id} label="Скачать" /></td>
        </tr>;
      })}</tbody>
    </Table>
    {last > 0 && <CursorPagination onPrevious={page > 0 ? () => setPage(page - 1) : undefined} onNext={page < last ? () => setPage(page + 1) : undefined} />}
  </Card>;
}
