"use client";

import Link from "next/link";
import { usePathname, useRouter } from "next/navigation";
import { useEffect, useState, type ReactNode } from "react";
import { ChevronDown, Ellipsis, LogOut, Plus, UserRound } from "lucide-react";
import { errorMessage } from "@/api/errors";
import { ActionMenu, DropdownMenu } from "@/components/ui/interactive";
import { Button, ErrorState, IconButton, Spinner } from "@/components/ui/primitives";
import { useUnreadCount } from "@/features/notifications/notification-api";
import { SharingIndicator } from "@/features/tracking/trip-sharing";
import { allowedWorkspaces, homePath } from "@/session/routes";
import { retrySession, signOut } from "@/session/session";
import { useSession } from "@/session/use-session";
import { AppShell, Header, Sidebar } from "./app-shell";
import { navigationGroups, workspaces, type Workspace } from "./navigation";

const clockFormat = new Intl.DateTimeFormat("ru-RU", { weekday: "short", day: "numeric", month: "long", hour: "2-digit", minute: "2-digit" });

function Clock() {
  const [now, setNow] = useState<Date>();
  useEffect(() => {
    const tick = () => setNow(new Date());
    const first = setTimeout(tick);
    const timer = setInterval(tick, 10_000);
    return () => { clearTimeout(first); clearInterval(timer); };
  }, []);
  return now && <time className="clock" dateTime={now.toISOString()}>{clockFormat.format(now)}</time>;
}

export function WorkspaceShell({ workspace, section, children }: { workspace: Workspace; section: string; children: ReactNode }) {
  const session = useSession();
  const router = useRouter();
  const pathname = usePathname();
  const [failure, setFailure] = useState<string>();
  const anonymous = session.status === "anonymous";
  const unread = useUnreadCount(session.status === "ready" && workspace !== "admin");

  useEffect(() => {
    if (anonymous) router.replace(`/login?next=${encodeURIComponent(pathname)}`);
  }, [anonymous, pathname, router]);

  if (session.status === "unavailable") {
    return <main className="centered full"><ErrorState title="Сервер не отвечает">
      <p>Вы не вышли из аккаунта. Проверьте подключение и повторите.</p>
      <Button onClick={retrySession}>Повторить</Button>
    </ErrorState></main>;
  }
  if (session.status !== "ready") return <main className="centered full"><Spinner /></main>;

  const { profile } = session;
  const allowed = allowedWorkspaces(profile.roles);
  const label = workspaces.find(item => item.value === workspace)!.label;
  const leave = async () => {
    setFailure(undefined);
    try {
      await signOut();
    } catch (error) {
      setFailure(errorMessage(error));
    }
  };

  if (!allowed.some(item => item.value === workspace)) {
    return <main className="centered full"><ErrorState title={`Кабинет «${label}» недоступен`}>
      <p>У вашего аккаунта нет этой роли.</p>
      <Link className="button primary" href={homePath(profile.roles)}>В мой кабинет</Link>
    </ErrorState></main>;
  }

  const action = workspace === "shipper"
    ? <Link className="button primary" href="/shipper/cargo/new"><Plus size={18} aria-hidden />Создать груз</Link>
    : workspace === "carrier" && <Link className="button primary" href="/carrier/trips/new"><Plus size={18} aria-hidden />Создать рейс</Link>;

  const sidebar = <Sidebar action={action} footer={<div className="profile">
    <span className="avatar"><UserRound size={18} aria-hidden /></span>
    <div><strong title={profile.displayName}>{profile.displayName}</strong><small>{label}</small></div>
    <ActionMenu label="Аккаунт" trigger={<IconButton label="Меню аккаунта"><Ellipsis size={18} aria-hidden /></IconButton>} items={[
      { label: "Профиль", icon: <UserRound size={16} aria-hidden />, onSelect: () => router.push(`/${workspace}/profile`) },
      { label: "Выйти", icon: <LogOut size={16} aria-hidden />, onSelect: () => void leave() },
    ]} />
  </div>}>
    {navigationGroups(workspace).map((items, index) => <div className="nav-group" key={index}>
      {items.map(({ id, label: name, icon: Icon }) => <Link key={id} className="nav-item" href={`/${workspace}/${id}`}
        aria-current={section === id ? "page" : undefined}>
        <Icon size={18} strokeWidth={1.75} aria-hidden /><span className="nav-label">{name}</span>
        {id === "notifications" && unread > 0 && <span className="nav-count">{unread > 99 ? "99+" : unread}<span className="sr-only"> непрочитанных</span></span>}
      </Link>)}
    </div>)}
  </Sidebar>;

  const header = <Header>
    {allowed.length > 1
      ? <DropdownMenu label="Рабочее пространство" value={workspace} items={allowed}
        onValueChange={value => router.push(`/${value}/overview`)}
        trigger={<Button variant="secondary">{label}<ChevronDown size={16} aria-hidden /></Button>} />
      : <strong>{label}</strong>}
    <SharingIndicator />
    <Clock />
  </Header>;

  return <AppShell sidebar={sidebar} header={header}>
    {failure && <p className="notice tone-danger" role="alert">{failure}</p>}
    {children}
  </AppShell>;
}
