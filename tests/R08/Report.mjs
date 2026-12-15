import { readFileSync } from "node:fs";
import { join } from "node:path";

const directory = process.argv[2];
if (!directory) throw Error("Pass the result directory printed by Scale.ps1");
const read = file => readFileSync(join(directory, file), "utf8");
const stats = read("stats.csv").trim().split(/\r?\n/).slice(1).map(line => {
  const [stamp, service, cpu, memory, block] = JSON.parse("[" + line + "]");
  const [, amount, unit] = memory.match(/^([\d.]+)([KMG]iB)/i);
  return { stamp: Date.parse(stamp), service, cpu: parseFloat(cpu),
    mib: amount * ({ kib: 1 / 1024, mib: 1, gib: 1024 })[unit.toLowerCase()], block };
});
function summary(values) {
  const sorted = [...values].sort((a, b) => a - b);
  const n = sorted.length;
  const p = q => sorted[Math.ceil(n * q / 100) - 1];
  return { n, sum: sorted.reduce((a, b) => a + b, 0), p50: p(50), p95: p(95), p99: p(99), max: sorted.at(-1) };
}
function aggregate(parts) {
  const names = new Set(parts.flatMap(Object.keys));
  const result = {};
  for (const name of names) result[name] = summary(parts.flatMap(part => part[name] ?? []));
  result.rps = result.http.n / result.elapsed.sum;
  result.errors = Object.keys(result).filter(k => k.startsWith("error.")).reduce((n, k) => n + result[k].n, 0);
  result.storage = {};
  for (const row of stats) {
    if (!parts.some(p => row.stamp >= p.startUnixMs[0] && row.stamp <= p.endUnixMs[0])) continue;
    const s = result.storage[row.service] ??= { cpu: 0, mib: 0 };
    s.cpu = Math.max(s.cpu, row.cpu);
    s.mib = Math.max(s.mib, row.mib);
    s.lastBlockCounters = row.block;
  }
  return result;
}
const results = {};
const all = [];
for (const rate of [10, 50, 100]) {
  const parts = [25, 100, 500].map(radius => {
    const name = rate + "-" + radius;
    const data = JSON.parse(read(name + ".json"));
    results[name] = aggregate([data]);
    all.push(data);
    return data;
  });
  results[rate] = aggregate(parts);
}
results.all = aggregate(all);
console.log(JSON.stringify(results, (_, value) => typeof value === "number" ? +value.toFixed(3) : value, 2));
