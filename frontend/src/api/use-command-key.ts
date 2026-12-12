"use client";

import { useCallback, useRef } from "react";
import { createCommandKey } from "./client";

// Repeating the same payload after a lost answer keeps its key, so the server does not run the command twice.
export function useCommandKey() {
  const last = useRef<{ payload: string; key: string }>(undefined);
  return useCallback((payload: unknown) => {
    const text = JSON.stringify(payload);
    if (last.current?.payload !== text) last.current = { payload: text, key: createCommandKey() };
    return last.current.key;
  }, []);
}
