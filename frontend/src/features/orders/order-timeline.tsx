import { Card } from "@/components/ui/primitives";
import { formatDateTime } from "@/lib/format";
import { defaultTimeZone } from "@/lib/time-zones";
import { orderSteps, type HistoryEntry } from "./order-model";

export function OrderTimeline({ history }: { history: HistoryEntry[] }) {
  return <Card className="panel"><h2>Ход заказа</h2><ol className="timeline">{orderSteps(history).map((step, index) =>
    <li key={index} className={step.at ? "done" : undefined} aria-current={index === history.length - 1 ? "step" : undefined}>
      <strong>{step.label}</strong>
      {step.at ? <p>{formatDateTime(step.at, defaultTimeZone)} МСК</p> : <p className="muted">Впереди</p>}
      {step.note && <p className="description">{step.note}</p>}
    </li>)}</ol></Card>;
}
