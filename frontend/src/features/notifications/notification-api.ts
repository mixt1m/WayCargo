"use client";

import { useEffect, useSyncExternalStore } from "react";
import { commandHeaders, createCommandKey, HttpError, readApiResponse } from "@/api/client";
import { api, sessionStore } from "@/session/session";
import type { Notification } from "./notification-model";

const POLL_MS = 60_000;

// The menu and the list show one number. It belongs to an account, so another one never sees it.
let unread: { owner?: string; count: number } = { count: 0 };
const listeners = new Set<() => void>();
const subscribe = (listener: () => void) => { listeners.add(listener); return () => { listeners.delete(listener); }; };
const readCount = () => unread.owner === sessionStore.get().profile?.id ? unread.count : 0;

function setCount(count: number) {
  unread = { owner: sessionStore.get().profile?.id, count };
  listeners.forEach(listener => listener());
}

async function loadPage(cursor: string | undefined, limit: number, signal: AbortSignal) {
  const page = readApiResponse(await api.GET("/api/v1/notifications", { params: { query: { cursor, limit } }, signal })).data!;
  if (!signal.aborted) setCount(Number(page.unreadCount));
  return page;
}
export const loadNotifications = (cursor: string | undefined, signal: AbortSignal) => loadPage(cursor, 20, signal);

export async function markRead({ id, version }: Notification): Promise<void> {
  try {
    readApiResponse(await api.POST("/api/v1/notifications/{id}/read", {
      params: { path: { id }, header: { ...commandHeaders(createCommandKey()), "If-Match": `"${version}"` } },
    }));
    setCount(Math.max(0, readCount() - 1));
  } catch (error) {
    // Reading is the only change a notification has, so another version means it was read in another tab.
    if (!(error instanceof HttpError && error.status === 412)) throw error;
  }
}

export function useUnreadCount(enabled: boolean): number {
  useEffect(() => {
    if (!enabled) return;
    const controller = new AbortController();
    const { signal } = controller;
    // A failure keeps the last number: the menu is not the place for an error.
    const poll = () => { if (!document.hidden) loadPage(undefined, 1, signal).catch(() => undefined); };
    poll();
    const timer = setInterval(poll, POLL_MS);
    document.addEventListener("visibilitychange", poll, { signal });
    return () => {
      controller.abort();
      clearInterval(timer);
    };
  }, [enabled]);
  return useSyncExternalStore(subscribe, readCount, () => 0);
}
