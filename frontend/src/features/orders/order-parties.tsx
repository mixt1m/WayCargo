import type { ReactNode } from "react";
import type { components } from "@/api/generated/waycargo-v1";
import { Card, StatusBadge } from "@/components/ui/primitives";
import { DownloadButton } from "@/features/documents/download-button";
import { formatRubles } from "@/lib/format";
import { orderStates, type Order } from "./order-model";

type Contact = components["schemas"]["AdminOrderView"]["driver"];

// The administrator's summary of an order: unlike its participants, they see both contacts at any stage.
export function OrderParties({ view, shipper, driver, children }: { view: Order; shipper: Contact; driver: Contact; children?: ReactNode }) {
  const { label, tone } = orderStates[view.order.state];
  return <Card className="panel summary">
    <StatusBadge tone={tone}>{label}</StatusBadge>
    <p className="price">{formatRubles(view.price)}</p>
    <dl className="details">
      <Party title="Отправитель" contact={shipper} /><Party title="Перевозчик" contact={driver} />{children}
    </dl>
    {view.evidenceId ? <DownloadButton id={view.evidenceId} label="Подтверждение доставки" className="matching-link" />
      : <p className="muted text-small">Подтверждения доставки пока нет.</p>}
  </Card>;
}

function Party({ title, contact }: { title: string; contact: Contact }) {
  return <div><dt>{title}</dt><dd>{contact?.displayName ?? "—"}
    <small>{contact?.phone ? <a href={`tel:${contact.phone.replace(/[^+\d]/g, "")}`}>{contact.phone}</a> : "телефон не указан"}</small></dd></div>;
}
