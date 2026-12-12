import { Bell, Boxes, ClipboardList, FileCheck, Gavel, History, LayoutGrid, PackageSearch, Route, Send, Star, Truck, UserRound, Users, type LucideIcon } from "lucide-react";

export const workspaces = [
  { value: "carrier", label: "Перевозчик" },
  { value: "shipper", label: "Отправитель" },
  { value: "admin", label: "Администратор" },
] as const;

export type Workspace = typeof workspaces[number]["value"];
export type NavigationItem = { id: string; label: string; icon: LucideIcon };

const overview = { id: "overview", label: "Обзор", icon: LayoutGrid };
const orders = { id: "orders", label: "Заказы", icon: ClipboardList };
const notifications = { id: "notifications", label: "Уведомления", icon: Bell };
const profile = { id: "profile", label: "Профиль", icon: UserRound };
const documents = { id: "documents", label: "Документы", icon: FileCheck };

export const navigation: Record<Workspace, readonly NavigationItem[]> = {
  carrier: [overview, { id: "fleet", label: "Мои автомобили", icon: Truck },
    { id: "trips", label: "Мои рейсы", icon: Route }, { id: "matching", label: "Подбор грузов", icon: PackageSearch },
    { id: "applications", label: "Мои отклики", icon: Send }, orders, documents, notifications, profile],
  shipper: [overview, { id: "cargo", label: "Мои грузы", icon: Boxes },
    { id: "applications", label: "Отклики перевозчиков", icon: Send }, orders, notifications, profile],
  admin: [overview, { id: "users", label: "Пользователи", icon: Users }, documents, orders,
    { id: "disputes", label: "Споры", icon: Gavel }, { id: "reviews", label: "Отзывы", icon: Star },
    { id: "audit", label: "Административный аудит", icon: History }, profile],
};

export function isWorkspace(value: string): value is Workspace {
  return workspaces.some(item => item.value === value);
}

// Personal sections stay together at the top, apart from the work of the role.
export function navigationGroups(workspace: Workspace): readonly (readonly NavigationItem[])[] {
  const personal = navigation[workspace].filter(item => item.id === "notifications" || item.id === "profile");
  return [personal, navigation[workspace].filter(item => !personal.includes(item))];
}
