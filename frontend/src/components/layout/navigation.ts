import { Bell, Boxes, ClipboardList, FileCheck, Gavel, History, LayoutGrid, PackageSearch, Route, Send, Star, Truck, UserRound, Users, type LucideIcon } from "lucide-react";

export const workspaces = [
  { value: "carrier", label: "Перевозчик" },
  { value: "shipper", label: "Отправитель" },
  { value: "admin", label: "Администратор" },
] as const;

export type Workspace = typeof workspaces[number]["value"];
type Item = { id: string; label: string; icon: LucideIcon };

const overview = { id: "overview", label: "Обзор", icon: LayoutGrid };
const orders = { id: "orders", label: "Заказы", icon: ClipboardList };
const notifications = { id: "notifications", label: "Уведомления", icon: Bell };
const profile = { id: "profile", label: "Профиль", icon: UserRound };
const documents = { id: "documents", label: "Документы", icon: FileCheck };

export const navigation: Record<Workspace, readonly Item[]> = {
  carrier: [overview, { id: "fleet", label: "Мои автомобили", icon: Truck },
    { id: "trips", label: "Мои рейсы", icon: Route }, { id: "matching", label: "Подбор грузов", icon: PackageSearch },
    { id: "applications", label: "Мои отклики", icon: Send }, orders, documents, notifications, profile],
  shipper: [overview, { id: "cargo", label: "Мои грузы", icon: Boxes },
    { id: "applications", label: "Отклики перевозчиков", icon: Send }, orders, notifications, profile],
  admin: [overview, { id: "users", label: "Пользователи", icon: Users }, documents, orders,
    { id: "disputes", label: "Споры", icon: Gavel }, { id: "reviews", label: "Отзывы", icon: Star },
    { id: "audit", label: "Административный аудит", icon: History }],
};
