"use client";

import { useEffect, useSyncExternalStore } from "react";
import { sessionStore, startSession } from "./session";

export function useSession() {
  const session = useSyncExternalStore(sessionStore.subscribe, sessionStore.get, sessionStore.getServer);
  useEffect(() => startSession(), []);
  return session;
}
