"use client";

import Link from "next/link";
import type { Workspace } from "@/components/layout/navigation";
import { Card, StatusBadge } from "@/components/ui/primitives";
import { useSession } from "@/session/use-session";

export function AccountOverview({ workspace }: { workspace: Workspace }) {
  const session = useSession();
  if (session.status !== "ready") return null;
  const { profile } = session;
  return <Card className="form-narrow" aria-labelledby="account-title">
    <h2 id="account-title">Здравствуйте, {profile.displayName}!</h2>
    <ul className="steps">
      <li><span>Почта {profile.email}</span><StatusBadge tone="success">Подтверждена</StatusBadge></li>
      <li><span>Телефон для связи по заказу</span>{profile.phone
        ? <StatusBadge tone="success">Указан</StatusBadge>
        : <Link href={`/${workspace}/profile`}>Добавить</Link>}</li>
    </ul>
  </Card>;
}
