"use strict";
// Synthetic lifecycle fixture only: no TLS, credentials, request dispatch or JSON parser.
const fs = require("node:fs");
const path = require("node:path");
const scratch = process.env.TEMP;
const scenario = path.basename(scratch || "");
if (!/^startup-(stall-write|stall-ready|ready|retained-write)-[a-f0-9]{32}$/.test(scenario)) process.exit(64);
fs.writeFileSync(path.join(scratch, "child.json"), JSON.stringify({ pid: process.pid, ppid: process.ppid }), { flag: "wx" });
setInterval(() => {}, 60000);
if (scenario.startsWith("startup-stall-write-")) {
  // Keep the process alive without opening/reading stdin.
} else if (scenario.startsWith("startup-stall-ready-")) {
  // Spend most of the startup budget before draining, then never announce ready.
  setTimeout(() => process.stdin.resume(), 4000);
} else {
  let announced = false;
  process.stdin.on("data", (chunk) => {
    if (!announced && chunk.includes(10)) {
      announced = true;
      process.stdout.write('{"kind":"ready","schemaVersion":1}\n');
    }
  });
}
