"use client";

import { useState } from "react";
import { HttpError } from "@/api/client";
import { errorCode, errorMessage } from "@/api/errors";
import { useCommandKey } from "@/api/use-command-key";
import type { Application } from "./application-model";

const messages: Record<string, string> = {
  TermsChanged: "Условия изменились, поэтому отклик закрыт. Причина указана в списке.",
  Expired: "Срок отклика закончился.",
  StaleVersion: "Груз, рейс или машина изменились во время проверки. Повторите.",
  StateConflict: "Решение уже принято или груз недоступен. Список обновлён.",
  PreconditionFailed: "Отклик изменился. Список обновлён, проверьте его и повторите.",
  ProviderUnavailable: "Маршрут сейчас не пересчитать: сервис недоступен. Отклик остаётся в силе, повторите позже.",
  QuotaExceeded: "Лимит расчёта маршрутов на сегодня исчерпан. Отклик остаётся в силе до своего срока.",
};

// Runs one command at a time. A conflict means the list is outdated, so it is read again and the dialog closes with it;
// any other failure stays in the dialog together with the typed text.
export function useDecision(refresh: () => void) {
  const commandKey = useCommandKey();
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<{ id: string; text: string }>();
  const [notice, setNotice] = useState<string>();

  async function decide(item: Application, action: string, send: (key: string) => Promise<void>): Promise<boolean> {
    setBusy(true);
    setFailure(undefined);
    setNotice(undefined);
    try {
      await send(commandKey({ id: item.id, version: item.version, action }));
      return true;
    } catch (error) {
      const text = messages[errorCode(error) ?? ""] ?? errorMessage(error);
      if (error instanceof HttpError && [404, 409, 412].includes(error.status)) {
        setNotice(text);
        refresh();
      } else {
        setFailure({ id: item.id, text });
      }
      return false;
    } finally {
      setBusy(false);
    }
  }
  return { busy, notice, decide, failureOf: (item: Application) => failure?.id === item.id ? failure.text : undefined };
}
