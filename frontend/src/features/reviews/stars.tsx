import { Star } from "lucide-react";

export function Stars({ rating }: { rating: number }) {
  return <span className="stars" role="img" aria-label={`Оценка ${rating} из 5`}>
    {[1, 2, 3, 4, 5].map(value => <Star key={value} size={16} className={value <= rating ? "filled" : undefined} aria-hidden />)}
  </span>;
}
