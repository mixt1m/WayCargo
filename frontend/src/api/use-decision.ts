"use client";

import { useState } from "react";
import { HttpError } from "./client";
import { errorCode, errorMessage } from "./errors";
import { useCommandKey } from "./use-command-key";

type Item = { id: string; version: string };

// Runs one command at a time. A conflict means the list is outdated, so it is read again and the dialog closes with it;
// any other failure stays in the dialog together with the typed text.
export function useDecision(refresh: () => void, messages: Record<string, string>) {
  const commandKey = useCommandKey();
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<{ id: string; text: string }>();
  const [notice, setNotice] = useState<string>();

  async function decide<T>(item: Item, action: string, send: (key: string) => Promise<T>): Promise<T | undefined> {
    setBusy(true);
    setFailure(undefined);
    setNotice(undefined);
    try {
      return await send(commandKey({ id: item.id, version: item.version, action }));
    } catch (error) {
      const text = messages[errorCode(error) ?? ""] ?? errorMessage(error);
      if (error instanceof HttpError && [404, 409, 412].includes(error.status)) {
        setNotice(text);
        refresh();
      } else {
        setFailure({ id: item.id, text });
      }
      return undefined;
    } finally {
      setBusy(false);
    }
  }
  return { busy, notice, decide, failureOf: (item: Item) => failure?.id === item.id ? failure.text : undefined };
}
