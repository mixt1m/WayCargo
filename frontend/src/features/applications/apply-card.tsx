"use client";

import Link from "next/link";
import { useState } from "react";
import { Send } from "lucide-react";
import { HttpError } from "@/api/client";
import { errorCode } from "@/api/errors";
import { useCommandKey } from "@/api/use-command-key";
import { ConfirmDialog } from "@/components/ui/interactive";
import { Button, Card } from "@/components/ui/primitives";
import { tripFailure } from "@/features/trips/trip-api";
import { formatRubles } from "@/lib/format";
import { submitApplication, type ApplicationInput } from "./application-api";

export function ApplyCard({ input, price, applied, onApplied, onOutdated, primary }: {
  input: ApplicationInput; price: Parameters<typeof formatRubles>[0]; applied?: string; onApplied: (id: string) => void;
  onOutdated: (code: string) => void;
  primary?: { vehicle: string; schedule: string; errors: Record<string, string> };
}) {
  const commandKey = useCommandKey();
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string>();
  const id = "recommendationId" in input ? input.recommendationId : input.primaryCalculationId;

  async function submit() {
    setBusy(true);
    setFailure(undefined);
    try {
      await submitApplication(input, commandKey(input));
      onApplied(id);
    } catch (error) {
      const code = errorCode(error) ?? "";
      if (["Expired", "StaleVersion", "NotFound"].includes(code) || (primary && (
        ["VehicleBusy", "DriverBusy", "CargoUnavailable", "CargoRevised", "EligibilityChanged", "StateConflict"].includes(code)
        || error instanceof HttpError && [401, 403, 404].includes(error.status)
      ))) {
        onOutdated(code || "Forbidden");
      } else {
        setFailure(tripFailure(error, {
          ...primary?.errors,
          StateConflict: primary
            ? "Отклик недоступен. Проверьте «Мои отклики» и обновите расчёт, если изменились условия перевозки."
            : "Откликнуться нельзя: по этому рейсу или грузу уже есть отклик без ответа, либо груз сняли с публикации. Проверьте «Мои отклики».",
        }));
      }
    }
    setBusy(false);
  }

  if (applied) {
    return <p className="notice tone-success" role="status">{applied === id ? "Отклик отправлен. Ответ отправителя появится в разделе"
      : "По этому рейсу уже отправлен отклик на другой груз. Дождитесь ответа или отзовите его в разделе"} <Link href="/carrier/applications">«Мои отклики»</Link>.</p>;
  }
  return <Card className="panel">
    <div className="row-between"><p>{primary
      ? "Рейс и заказ появятся после подтверждения отправителем. До этого автомобиль остаётся доступен."
      : "Подходит? Отправьте отклик, отправитель выберет перевозчика сам."}</p>
      <ConfirmDialog trigger={<Button loading={busy}><Send size={16} aria-hidden />Откликнуться</Button>} title="Отправить отклик?"
        description={primary
          ? `Перевозка за ${formatRubles(price)}. ${primary.vehicle} · ${primary.schedule}. Отправка отклика не создаёт рейс и не резервирует автомобиль.`
          : `Вы согласны перевезти груз за ${formatRubles(price)}. Пока отправитель не ответит, по этому рейсу нельзя откликнуться на другой груз. Отклик можно отозвать.`}
        confirmLabel="Отправить" closeOnConfirm onConfirm={() => void submit()} /></div>
    {failure && <p className="notice tone-danger table-note" role="alert">{failure}</p>}
  </Card>;
}
