import type { ReactNode } from "react";
import { Truck } from "lucide-react";

export function AppShell({ sidebar, header, children }: { sidebar: ReactNode; header: ReactNode; children: ReactNode }) {
  return <div className="shell">
    <a className="skip-link" href="#main">К содержимому</a>
    {sidebar}
    <div className="workspace">
      {header}
      <main id="main" className="main" tabIndex={-1}>{children}</main>
    </div>
  </div>;
}

export function Sidebar({ children, footer, action }: { children: ReactNode; footer: ReactNode; action?: ReactNode }) {
  return <aside className="sidebar">
    <div className="brand">
      <span className="brand-icon"><Truck size={23} strokeWidth={2} aria-hidden /></span>
      <div><strong>WayCargo</strong><small>Грузоперевозки</small></div>
    </div>
    <nav className="sidebar-nav" aria-label="Разделы рабочего пространства">{children}</nav>
    {action && <div className="sidebar-action">{action}</div>}
    <div className="sidebar-footer">{footer}</div>
  </aside>;
}

export function Header({ children }: { children: ReactNode }) {
  return <header className="header">{children}</header>;
}

export function PageHeader({ title, description, children }: { title: string; description?: string; children?: ReactNode }) {
  return <div className="page-header">
    <div><h1>{title}</h1>{description && <p>{description}</p>}</div>
    {children}
  </div>;
}
