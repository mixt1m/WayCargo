"use client";

import { Card } from "@/components/ui/primitives";
import { useSession } from "@/session/use-session";
import { ReviewList } from "./review-list";

export function OwnReviews() {
  const id = useSession().profile?.id;
  return id && <Card className="panel form-narrow"><h2>Отзывы обо мне</h2>
    <p className="muted text-small table-note">Их видят отправители, когда выбирают перевозчика.</p>
    <ReviewList driverId={id} /></Card>;
}
