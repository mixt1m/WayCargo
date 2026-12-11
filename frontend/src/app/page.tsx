import Link from "next/link";
import { ArrowUpRight, Truck } from "lucide-react";

export default function Home() {
  return <main className="welcome">
    <span className="brand-icon"><Truck aria-hidden size={24} /></span>
    <h1>WayCargo</h1>
    <p>Рабочее пространство для грузоперевозок.</p>
    {process.env.NODE_ENV === "development" && (
      <Link className="button primary" href="/prototype">Открыть демо <ArrowUpRight aria-hidden size={16} /></Link>
    )}
  </main>;
}
