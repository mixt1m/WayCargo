import { createRoot } from "react-dom/client";
import { OrderTrackingMap } from "../../src/Modules/Tracking/Web/OrderTrackingMap";

createRoot(document.getElementById("root")!).render(
  <OrderTrackingMap orderId="synthetic-order" tileKey="" accessToken={async () => "synthetic-token"} />,
);
