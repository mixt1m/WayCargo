"use client";

import { useRouter } from "next/navigation";
import { useEffect } from "react";
import { Button, ErrorState, Spinner } from "@/components/ui/primitives";
import { homePath } from "@/session/routes";
import { retrySession } from "@/session/session";
import { useSession } from "@/session/use-session";

export function SessionRedirect() {
  const session = useSession();
  const router = useRouter();
  useEffect(() => {
    if (session.status === "ready") router.replace(homePath(session.profile.roles));
    if (session.status === "anonymous") router.replace("/login");
  }, [router, session]);

  return <main className="centered full">
    {session.status === "unavailable"
      ? <ErrorState title="Сервер не отвечает"><Button onClick={retrySession}>Повторить</Button></ErrorState>
      : <Spinner />}
  </main>;
}
