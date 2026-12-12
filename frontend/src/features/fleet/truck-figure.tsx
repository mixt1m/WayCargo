export function TruckFigure() {
  return <svg className="truck-figure" viewBox="0 0 168 84" aria-hidden="true">
    <rect className="truck-body" x="56" y="6" width="108" height="56" rx="3" />
    <path className="truck-cab" d="M6 62V38l12-18a6 6 0 0 1 5-3h27v45Z" />
    <path className="truck-window" d="M15 38l9-14h16v14Z" />
    <path className="truck-frame" d="M4 62h160v5H4Z" />
    {[30, 130].map(x => <g key={x}><circle className="truck-wheel" cx={x} cy="68" r="10" /><circle className="truck-hub" cx={x} cy="68" r="4" /></g>)}
  </svg>;
}
