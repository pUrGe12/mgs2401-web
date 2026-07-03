const $ = (s) => document.querySelector(s);
const el = (t, cls, txt) => {
  const n = document.createElement(t);
  if (cls) n.className = cls;
  if (txt != null) n.textContent = txt;
  return n;
};
const hex = (n) => (n == null ? "—" : "0x" + n.toString(16).padStart(6, "0"));

const fileInput = $("#file");
const drop = $("#drop");
const runBtn = $("#run");
const statusEl = $("#status");
const resultsEl = $("#results");

let chosen = null;

function pick(file) {
  chosen = file;
  runBtn.disabled = !file;
  if (file) {
    drop.classList.add("has-file");
    $("#dropTitle").textContent = file.name;
    $("#dropHint").textContent = (file.size / 1024).toFixed(0) + " KB · ready to boot";
  }
}

fileInput.addEventListener("change", (e) => pick(e.target.files[0] || null));
["dragenter", "dragover"].forEach((ev) =>
  drop.addEventListener(ev, (e) => { e.preventDefault(); drop.classList.add("drag"); }));
["dragleave", "drop"].forEach((ev) =>
  drop.addEventListener(ev, (e) => { e.preventDefault(); drop.classList.remove("drag"); }));
drop.addEventListener("drop", (e) => {
  const f = e.dataTransfer.files[0];
  if (f) { fileInput.files = e.dataTransfer.files; pick(f); }
});

$("#form").addEventListener("submit", async (e) => {
  e.preventDefault();
  if (!chosen) return;
  runBtn.disabled = true;
  resultsEl.hidden = true;
  resultsEl.innerHTML = "";
  showStatus(true, "Booting firmware on the MGS2401 model…");

  const body = new FormData();
  body.append("firmware", chosen);
  try {
    const res = await fetch((window.API_BASE || "") + "/analyze", { method: "POST", body });
    const data = await res.json();
    if (!data.ok) { showError(data.error || "Analysis failed."); return; }
    statusEl.hidden = true;
    render(data);
  } catch (err) {
    showError("Could not reach the server: " + err.message);
  } finally {
    runBtn.disabled = false;
  }
});

function showStatus(spin, text) {
  statusEl.hidden = false;
  statusEl.className = "status";
  statusEl.innerHTML = "";
  if (spin) statusEl.appendChild(el("span", "spinner"));
  statusEl.appendChild(el("span", null, text));
}
function showError(text) {
  statusEl.hidden = false;
  statusEl.className = "status error";
  statusEl.textContent = text;
}

function plural(n, word) { return `${n} ${word}${n === 1 ? "" : "s"}`; }

function render(d) {
  statusEl.hidden = true;
  resultsEl.hidden = false;
  resultsEl.innerHTML = "";

  // summary pills
  const pills = el("div", "pillrow");
  pills.appendChild(pill(d.booted ? "Booted ✓" : "No console output"));
  pills.appendChild(pill(`${plural(d.counts.modeled_touched, "modeled region")} used`));
  pills.appendChild(pill(`${plural(d.counts.stubbed_touched, "stubbed region")} hit`));
  pills.appendChild(pill(`${d.wall_seconds}s · ${d.sim_seconds}s sim`));
  resultsEl.appendChild(pills);

  // verdict
  const vb = block("Verdict");
  const vcard = el("div", "verdict");
  d.verdict.forEach((line) => {
    const row = el("div", "row");
    const ico = el("span", "ico", line.toUpperCase().includes("STUB") ? "⚠️" : "✓");
    row.appendChild(ico);
    row.appendChild(el("span", null, line));
    vcard.appendChild(row);
  });
  vb.appendChild(vcard);
  resultsEl.appendChild(vb);

  // console
  const cb = block("UART0 console");
  const pre = el("pre", "console");
  const text = (d.console || "").replace(/\s+$/, "");
  if (text) pre.textContent = text + (d.console_truncated ? "\n…(truncated)" : "");
  else { pre.classList.add("empty"); pre.textContent = "(no console output in the run window)"; }
  cb.appendChild(pre);
  resultsEl.appendChild(cb);

  // coverage by category
  const gb = block("What the firmware touched");
  d.summary.forEach((g) => {
    if (g.touched.length === 0 && g.category !== "custom-model" && g.category !== "stubbed") return;
    const grp = el("div", "group");
    const head = el("div", "group-head");
    const nm = el("div", "group-name");
    nm.appendChild(dot(g.modeled ? "modeled" : "stubbed"));
    nm.appendChild(document.createTextNode(" " + g.label));
    head.appendChild(nm);
    head.appendChild(el("div", "group-count", `${g.touched.length} of ${g.total} touched`));
    grp.appendChild(head);

    const chips = el("div", "chips");
    if (g.touched.length === 0) {
      chips.appendChild(el("span", "chip none", "none touched"));
    } else {
      g.touched.forEach((t) => {
        const c = el("span", "chip " + (t.modeled ? "is-modeled" : "is-stubbed"));
        c.appendChild(document.createTextNode(t.label || t.name));
        c.appendChild(el("span", "n", `${t.hits}×`));
        chips.appendChild(c);
      });
    }
    grp.appendChild(chips);
    gb.appendChild(grp);
  });
  resultsEl.appendChild(gb);

  // access table
  const ab = block("Access log");
  const wrap = el("div", "tablewrap");
  const table = el("table");
  const thead = el("thead");
  const htr = el("tr");
  ["Region", "Address", "PLIC", "Reads", "Writes", "Status"].forEach((h, i) => {
    const th = el("th", i >= 3 && i <= 4 ? "num" : null, h);
    htr.appendChild(th);
  });
  thead.appendChild(htr);
  table.appendChild(thead);
  const tb = el("tbody");
  d.access.forEach((r) => {
    const tr = el("tr");
    const c0 = el("td");
    c0.appendChild(document.createTextNode(r.label || r.name));
    if (r.example_reg) c0.appendChild(el("span", "mono", "  " + r.example_reg));
    tr.appendChild(c0);
    tr.appendChild(el("td", "mono", hex(r.base)));
    tr.appendChild(el("td", "mono", r.plic ? String(r.plic) : "—"));
    tr.appendChild(el("td", "num", String(r.reads)));
    tr.appendChild(el("td", "num", String(r.writes)));
    const st = el("td");
    st.appendChild(el("span", "tag " + (r.modeled ? "modeled" : "stubbed"),
      r.modeled ? "modeled" : "stubbed"));
    tr.appendChild(st);
    tb.appendChild(tr);
  });
  table.appendChild(tb);
  wrap.appendChild(table);
  ab.appendChild(wrap);
  resultsEl.appendChild(ab);
}

function block(labelText) {
  const b = el("div", "block");
  b.appendChild(el("p", "label", labelText));
  return b;
}
function pill(text) {
  const p = el("span", "pill");
  p.innerHTML = text.replace(/(\d+)/g, "<b>$1</b>");
  return p;
}
function dot(kind) { return el("span", "dot " + kind); }
