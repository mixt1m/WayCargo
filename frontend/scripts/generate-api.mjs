import { mkdir, readFile, writeFile } from "node:fs/promises";
import { resolve } from "node:path";
import { pathToFileURL } from "node:url";
import openapiTS, { astToString } from "openapi-typescript";

const [source, mode] = process.argv.slice(2);
if (!source || (mode !== undefined && mode !== "--check")) {
  throw new Error("Usage: npm run generate:api -- <file-or-https-url> [--check]");
}

let schema;
if (/^https?:\/\//i.test(source)) {
  const url = new URL(source);
  if (url.protocol !== "https:" && !["127.0.0.1", "localhost", "[::1]"].includes(url.hostname)) {
    throw new Error("OpenAPI URL must use HTTPS or loopback HTTP.");
  }
  const response = await fetch(url, { signal: AbortSignal.timeout(15_000), redirect: "error" });
  if (!response.ok) throw new Error(`OpenAPI returned HTTP ${response.status}.`);
  schema = await response.json();
} else {
  schema = pathToFileURL(resolve(source));
}

const directory = new URL("../src/api/generated/", import.meta.url);
const target = new URL("waycargo-v1.d.ts", directory);
const header = "/**\n * Generated from WayCargo OpenAPI v1. Run npm run generate:api to update.\n */\n\n";
const types = header + astToString(await openapiTS(schema, { alphabetize: true }));

if (mode === "--check") {
  const current = await readFile(target, "utf8");
  if (current.replaceAll("\r\n", "\n") !== types) {
    throw new Error("Generated API types differ from OpenAPI. Regenerate and review the diff.");
  }
} else {
  await mkdir(directory, { recursive: true });
  await writeFile(target, types);
}
