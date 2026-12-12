"use client";

import { useEffect, useState } from "react";

// Takes the one-time token from a mail link and removes it from the address bar and history.
// undefined: not read yet, null: the link is incomplete.
export function useLinkToken() {
  const [link, setLink] = useState<{ userId: string; token: string } | null>();
  useEffect(() => {
    const timer = setTimeout(() => {
      const query = new URLSearchParams(window.location.search);
      const userId = query.get("userId");
      const token = query.get("token");
      setLink(userId && token ? { userId, token } : null);
      window.history.replaceState(window.history.state, "", window.location.pathname);
    });
    return () => clearTimeout(timer);
  }, []);
  return link;
}
