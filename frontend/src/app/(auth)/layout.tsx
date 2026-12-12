import type { ReactNode } from "react";
import { Truck } from "lucide-react";

export default function AuthLayout({ children }: { children: ReactNode }) {
  return <div className="auth">
    <aside className="auth-side">
      <div className="brand">
        <span className="brand-icon"><Truck size={23} aria-hidden /></span>
        <div><strong>WayCargo</strong><small>Грузоперевозки</small></div>
      </div>
      <div>
        <h2>Попутный груз для вашего рейса</h2>
        <p>Перевозчик видит, как груз изменит маршрут, время и прибыль. Отправитель выбирает из нескольких откликов по своей цене.</p>
      </div>
      <p>Закрытая демонстрация на синтетических данных</p>
    </aside>
    <main className="auth-body">{children}</main>
  </div>;
}
