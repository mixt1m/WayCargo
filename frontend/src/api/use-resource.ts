"use client";

import { useCallback, useEffect, useState } from "react";
import type { CursorPage } from "./client";
import { errorMessage } from "./errors";

type State<T> = { load: (signal: AbortSignal) => Promise<T>; attempt: number; data?: T; failure?: string };

// Keeps the cursors of the pages opened so far, because the API only moves forward. `load` must be stable.
export function useCursorPages<P extends CursorPage<unknown>>(load: (cursor: string | undefined, signal: AbortSignal) => Promise<P>) {
  const [cursors, setCursors] = useState<(string | undefined)[]>([undefined]);
  const cursor = cursors.at(-1);
  const { data, failure, reload } = useResource(useCallback((signal: AbortSignal) => load(cursor, signal), [load, cursor]));
  const next = data?.nextCursor;
  return {
    data, failure, reload,
    isFirst: cursors.length === 1,
    onPrevious: cursors.length > 1 ? () => setCursors(cursors.slice(0, -1)) : undefined,
    onNext: next ? () => setCursors([...cursors, next]) : undefined,
  };
}

// Loads data for the current `load`, which callers keep stable with useCallback. A late answer is dropped.
export function useResource<T>(load: (signal: AbortSignal) => Promise<T>, revalidateMs?: number) {
  const [attempt, setAttempt] = useState(0);
  const [state, setState] = useState<State<T>>();

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    let timer: ReturnType<typeof setTimeout>;
    let pending = false;
    const read = async () => {
      if (pending) return;
      pending = true;
      clearTimeout(timer);
      try {
        const data = await load(revalidateMs ? AbortSignal.any([signal, AbortSignal.timeout(revalidateMs)]) : signal);
        if (!signal.aborted) setState({ load, attempt, data });
      } catch (error) {
        if (!signal.aborted) setState({ load, attempt, failure: errorMessage(error) });
      } finally {
        pending = false;
        if (!signal.aborted && revalidateMs) timer = setTimeout(() => {
          if (!document.hidden) void read();
        }, revalidateMs);
      }
    };
    void read();
    if (revalidateMs) document.addEventListener("visibilitychange", () => {
      if (!document.hidden) void read();
    }, { signal });
    return () => {
      controller.abort();
      clearTimeout(timer);
    };
  }, [load, attempt, revalidateMs]);

  const current = state?.load === load && state.attempt === attempt ? state : undefined;
  return {
    data: current?.data,
    failure: current?.failure,
    reload: useCallback(() => setAttempt(value => value + 1), []),
    replace: useCallback((data: T) => setState({ load, attempt, data }), [load, attempt]),
  };
}
