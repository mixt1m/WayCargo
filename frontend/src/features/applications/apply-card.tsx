"use client";

import Link from "next/link";
import { useState } from "react";
import { Send } from "lucide-react";
import { HttpError } from "@/api/client";
import { useCommandKey } from "@/api/use-command-key";
import { ConfirmDialog } from "@/components/ui/interactive";
import { Button, Card } from "@/components/ui/primitives";
import { tripFailure } from "@/features/trips/trip-api";
import { formatRubles } from "@/lib/format";
import { submitApplication } from "./application-api";

// A trip holds one unanswered application, so after a success the other offers are closed as well.
export function ApplyCard({ recommendationId, price, applied, onApplied, onOutdated }: {
  recommendationId: string; price: Parameters<typeof formatRubles>[0]; applied?: string; onApplied: (id: string) => void;
  onOutdated: () => void;
}) {
  const commandKey = useCommandKey();
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string>();

  async function submit() {
    setBusy(true);
    setFailure(undefined);
    try {
      await submitApplication(recommendationId, commandKey(recommendationId));
      onApplied(recommendationId);
    } catch (error) {
      if (error instanceof HttpError && ["Expired", "StaleVersion", "NotFound"].includes(error.problem?.code ?? "")) {
        onOutdated();
      } else {
        setFailure(tripFailure(error, {
          StateConflict: "Откликнуться нельзя: по этому рейсу или грузу уже есть отклик без ответа, либо груз сняли с публикации. Проверьте «Мои отклики».",
        }));
      }
    }
    setBusy(false);
  }

  if (applied) {
    return <p className="notice tone-success" role="status">{applied === recommendationId ? "Отклик отправлен. Ответ отправителя появится в разделе"
      : "По этому рейсу уже отправлен отклик на другой груз. Дождитесь ответа или отзовите его в разделе"} <Link href="/carrier/applications">«Мои отклики»</Link>.</p>;
  }
  return <Card className="panel">
    <div className="row-between"><p>Подходит? Отправьте отклик, отправитель выберет перевозчика сам.</p>
      <ConfirmDialog trigger={<Button loading={busy}><Send size={16} aria-hidden />Откликнуться</Button>} title="Отправить отклик?"
        description={`Вы согласны перевезти груз за ${formatRubles(price)}. Пока отправитель не ответит, по этому рейсу нельзя откликнуться на другой груз. Отклик можно отозвать.`}
        confirmLabel="Отправить" closeOnConfirm onConfirm={() => void submit()} /></div>
    {failure && <p className="notice tone-danger table-note" role="alert">{failure}</p>}
  </Card>;
}
