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
export function useResource<T>(load: (signal: AbortSignal) => Promise<T>) {
  const [attempt, setAttempt] = useState(0);
  const [state, setState] = useState<State<T>>();

  useEffect(() => {
    const controller = new AbortController();
    load(controller.signal).then(
      data => { if (!controller.signal.aborted) setState({ load, attempt, data }); },
      (error: unknown) => { if (!controller.signal.aborted) setState({ load, attempt, failure: errorMessage(error) }); });
    return () => controller.abort();
  }, [load, attempt]);

  const current = state?.load === load && state.attempt === attempt ? state : undefined;
  return {
    data: current?.data,
    failure: current?.failure,
    reload: useCallback(() => setAttempt(value => value + 1), []),
    replace: useCallback((data: T) => setState({ load, attempt, data }), [load, attempt]),
  };
}
