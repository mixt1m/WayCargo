import Link from "next/link";

export default function NotFound() {
  return <main className="centered full"><div className="message">
    <h1>Страница не найдена</h1>
    <p>Проверьте адрес или вернитесь в кабинет.</p>
    <Link className="button primary" href="/">На главную</Link>
  </div></main>;
}
