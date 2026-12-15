"use client";

import { ArrowDownRight, ArrowRight, ArrowUpRight, Bell, Boxes, ChevronDown, ClipboardList, Layers3, PackageCheck, Plus, Route, Send, Truck, UserRound } from "lucide-react";
import { useState } from "react";
import { AppShell, Header, PageHeader, Sidebar } from "@/components/layout/app-shell";
import { navigation, workspaces, type Workspace } from "@/components/layout/navigation";
import { Dialog, DropdownMenu, Tooltip } from "@/components/ui/interactive";
import { Badge, Button, Card, EmptyState, IconButton, ProgressBar, StatCard, StatusBadge, Table } from "@/components/ui/primitives";
import { formatRubles } from "@/lib/format";
import { recommendations, trips } from "./demo-data";

function ActiveTrips() {
  return <Table label="Активные рейсы">
    <thead><tr>{["Маршрут", "Автомобиль", "Прибытие", "Статус"].map(label => <th key={label} scope="col">{label}</th>)}</tr></thead>
    <tbody>{trips.map(trip => <tr key={trip.id}>
      <th scope="row"><strong className="trip-route">{trip.from}<ArrowRight size={13} aria-hidden />{trip.to}</strong><small>{trip.id}</small></th>
      <td><strong>{trip.vehicle}</strong><small>{trip.plate}</small></td>
      <td className="no-wrap">{trip.arrival}</td>
      <td><StatusBadge tone={trip.tone}>{trip.status}</StatusBadge></td>
    </tr>)}</tbody>
  </Table>;
}

function VehicleLoad() {
  return <Card className="panel" aria-labelledby="load-title">
    <div className="row-between panel-heading"><h2 id="load-title">Загрузка транспорта</h2><span className="muted text-small">По массе</span></div>
    <div className="load-list">{trips.map((trip, index) => <div className="load-item" key={trip.id}>
      <span className="load-icon"><Truck size={18} aria-hidden /></span>
      <div>
        <div className="row-between"><strong>{trip.vehicle}</strong><strong className={index === 0 ? "warning-text" : "success-text"}>{trip.load}%</strong></div>
        <ProgressBar label={`Загрузка ${trip.vehicle}`} value={trip.load} tone={index === 0 ? "warning" : "success"} />
        <small>{trip.mass}</small>
      </div>
    </div>)}</div>
  </Card>;
}

function CargoRecommendations() {
  return <div className="recommendations">{recommendations.map(item => <article className="cargo" key={item.id}>
    <div className="row-between"><span className="cargo-icon"><Boxes size={17} aria-hidden /></span><Badge tone="accent">{item.trip}</Badge></div>
    <h3>{item.title}</h3>
    <p>{item.route}</p>
    <p className="cargo-spec">{item.mass} кг <span aria-hidden>·</span> {item.volume} м³ <span aria-hidden>·</span> +{item.detour} км</p>
    <div className="row-between cargo-footer">
      <strong>{formatRubles({ amount: item.rate, currency: "RUB" })}</strong>
      <Dialog
        trigger={<IconButton label={`Рекомендация «${item.title}»`}><ArrowUpRight size={18} aria-hidden /></IconButton>}
        title={item.title}
        description={`${item.route} · ${item.id} · демонстрационная рекомендация`}
      >
        <dl className="details">
          <div><dt>Рейс</dt><dd>{item.trip}</dd></div>
          <div><dt>Масса</dt><dd>{item.mass} кг</dd></div>
          <div><dt>Объём</dt><dd>{item.volume} м³</dd></div>
          <div><dt>Добавка к маршруту</dt><dd>+{item.detour} км</dd></div>
          <div><dt>Оплата</dt><dd>{formatRubles({ amount: item.rate, currency: "RUB" })}</dd></div>
        </dl>
      </Dialog>
    </div>
  </article>)}</div>;
}

const events = [
  { title: "Рейс начат", note: "РС-1042 · Москва → Казань", time: "10:42", icon: Route, tone: "accent" },
  { title: "Отклик принят", note: "ГР-203 · Нижний Новгород", time: "09:18", icon: PackageCheck, tone: "success" },
  { title: "Документ проверен", note: "СТС · Volvo FH", time: "Вчера", icon: ClipboardList, tone: "neutral" },
] as const;

function Events() {
  return <ul className="events">{events.map(({ title, note, time, icon: Icon, tone }) => <li key={title}>
    <span className={`event-icon tone-${tone}`}><Icon size={16} aria-hidden /></span>
    <div><strong>{title}</strong><small>{note}</small></div>
    <time>{time}</time>
  </li>)}</ul>;
}

export function Dashboard() {
  const [workspace, setWorkspace] = useState<Workspace>("carrier");
  const [section, setSection] = useState("overview");
  const role = workspaces.find(item => item.value === workspace)!;
  const title = navigation[workspace].find(item => item.id === section)?.label ?? "Обзор";
  const isOverview = workspace === "carrier" && section === "overview";
  const sidebar = <Sidebar
    action={workspace === "carrier" && <Dialog
      trigger={<Button><Plus size={18} aria-hidden />Создать рейс</Button>}
      title="Создание рейса"
      description="Форма создания рейса будет доступна в рабочем кабинете перевозчика."
    />}
    footer={<div className="profile"><span className="avatar"><UserRound size={18} aria-hidden /></span>
      <div><strong>Гостевой просмотр</strong><small>{role.label}</small></div></div>}
  >
    <div className="nav-caption">Рабочее пространство</div>
    {navigation[workspace].map(({ id, label, icon: Icon }) => (
      <button key={id} type="button" className="nav-item" aria-current={section === id ? "page" : undefined} onClick={() => setSection(id)}>
        <Icon size={18} strokeWidth={1.75} aria-hidden /><span className="nav-label">{label}</span>
      </button>
    ))}
  </Sidebar>;
  const header = <Header>
    <div className="header-context"><Layers3 size={18} aria-hidden /><span>Рабочее пространство</span></div>
    <div className="header-actions">
      <Badge tone="accent">Демонстрационные данные</Badge>
      {workspace !== "admin" && <Tooltip label="Уведомления">
        <IconButton label="Уведомления" onClick={() => setSection("notifications")}><Bell size={19} aria-hidden /></IconButton>
      </Tooltip>}
      <DropdownMenu
        trigger={<Button variant="secondary">{role.label}<ChevronDown size={16} aria-hidden /></Button>}
        label="Рабочее пространство" value={workspace} items={workspaces}
        onValueChange={value => {
          const selected = workspaces.find(item => item.value === value);
          if (selected) {
            setWorkspace(selected.value);
            setSection("overview");
          }
        }}
      />
    </div>
  </Header>;

  return <AppShell sidebar={sidebar} header={header}>
    <PageHeader title={title} description={isOverview ? "Рейсы, загрузка транспорта и попутные грузы" : undefined}>
      {isOverview && <span className="overview-date"><span className="date-dot" aria-hidden />Пятница, 11 декабря</span>}
    </PageHeader>
    {isOverview ? <>
      <div className="stats-grid">
        <StatCard label="Активные рейсы" value="3" note="2 в пути · 1 запланирован" icon={<Route size={21} />} />
        <StatCard label="Автомобили в парке" value="8" note="3 на рейсах · 5 свободны" tone="neutral" icon={<Truck size={21} />} />
        <StatCard label="Рекомендации" value="2" note="Для двух активных рейсов" tone="success" icon={<Boxes size={21} />} />
        <StatCard label="Отклики в ожидании" value="4" note="2 истекают сегодня" tone="warning" icon={<Send size={20} />} />
      </div>
      <div className="dashboard-grid">
        <Card className="panel" aria-labelledby="trips-title">
          <div className="row-between panel-heading"><h2 id="trips-title">Активные рейсы</h2>
            <Button className="text-button" variant="ghost" onClick={() => setSection("trips")}>Все рейсы<ArrowRight size={15} aria-hidden /></Button>
          </div>
          <ActiveTrips />
        </Card>
        <VehicleLoad />
        <Card className="panel" aria-labelledby="cargo-title">
          <div className="row-between panel-heading"><h2 id="cargo-title">Рекомендации грузов</h2>
            <Button className="text-button" variant="ghost" onClick={() => setSection("matching")}>К подбору<ArrowRight size={15} aria-hidden /></Button>
          </div>
          <CargoRecommendations />
        </Card>
        <Card className="panel" aria-labelledby="events-title">
          <div className="row-between panel-heading"><h2 id="events-title">Последние события</h2>
            <IconButton label="Все уведомления" onClick={() => setSection("notifications")}><ArrowUpRight size={18} aria-hidden /></IconButton>
          </div>
          <Events />
        </Card>
      </div>
    </> : <Card className="panel section-view">
      {workspace === "carrier" && section === "trips" ? <ActiveTrips /> :
        workspace === "carrier" && section === "matching" ? <CargoRecommendations /> :
        workspace === "carrier" && section === "notifications" ? <Events /> :
        <EmptyState title="Раздел в разработке"><p>Здесь появится рабочий интерфейс раздела.</p></EmptyState>}
      {workspace === "carrier" && <Button variant="secondary" onClick={() => setSection("overview")}><ArrowDownRight aria-hidden size={16} />К обзору</Button>}
    </Card>}
  </AppShell>;
}
