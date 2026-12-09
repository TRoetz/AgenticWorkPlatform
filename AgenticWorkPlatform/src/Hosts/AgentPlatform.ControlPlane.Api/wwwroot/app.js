(() => {
  const $ = (selector) => document.querySelector(selector);
  const message = (text) => { $("#message").textContent = text; };
  let credentials = { actor: "", token: "" };
  async function request(path, options = {}) {
    const headers = new Headers(options.headers || {});
    if (credentials.token) headers.set("Authorization", `Bearer ${credentials.token}`);
    else if (credentials.actor) headers.set("X-Actor-Id", credentials.actor);
    if (options.body && !(options.body instanceof FormData)) headers.set("Content-Type", "application/json");
    const response = await fetch(`/api/v1${path}`, { ...options, headers });
    if (!response.ok) {
      const detail = await response.text();
      throw new Error(`${response.status}: ${detail.slice(0, 250)}`);
    }
    return response.status === 204 ? null : response.json().catch(() => null);
  }
  function card(title, status, detail, actions = []) {
    const node = document.createElement("article");
    node.className = "card";
    const heading = document.createElement("h3"); heading.textContent = title;
    const state = document.createElement("span"); state.className = "status"; state.textContent = status;
    const meta = document.createElement("div"); meta.className = "meta"; meta.textContent = detail;
    node.append(heading, state, meta);
    if (actions.length) {
      const row = document.createElement("div"); row.className = "actions";
      for (const [label, action] of actions) {
        const button = document.createElement("button"); button.textContent = label;
        button.addEventListener("click", async () => { try { await action(); } catch (error) { message(error.message); } });
        row.append(button);
      }
      node.append(row);
    }
    return node;
  }
  async function loadWork() {
    const root = $("#work-list"); root.replaceChildren();
    const items = await request("/work-items");
    for (const item of items || []) {
      root.append(card(item.title, item.state, `ID ${item.id} · version ${item.version} · ${item.correlationId}`,
        item.state === "Draft" ? [["Submit", async () => {
          await request(`/work-items/${item.id}/submit`, { method: "POST", headers: { "If-Match": `"${item.version}"` } }); await loadWork();
        }]] : item.state === "AwaitingAcceptance" ? [["Accept", async () => {
          await request(`/work-items/${item.id}/accept`, { method: "POST", headers: { "If-Match": `"${item.version}"` } }); await loadWork();
        }]] : []));
    }
    if (!items?.length) root.innerHTML = '<p class="empty">No work items yet.</p>';
  }
  async function loadApprovals() {
    const root = $("#approval-list"); root.replaceChildren();
    const items = await request("/approvals?status=Pending");
    for (const item of items || []) {
      const actions = item.status === "Pending" ? ["Approved", "Rejected"].map((decision) => [decision, async () => {
        await request(`/approvals/${item.id}/resolve`, { method: "POST", body: JSON.stringify({ decision, version: item.version }) }); await loadApprovals();
      }]) : [];
      root.append(card(`${item.actionType} · ${item.targetResource}`, item.status, `Requester ${item.requesterId} · ${item.payloadHash}`, actions));
    }
    if (!items?.length) root.innerHTML = '<p class="empty">No pending approvals.</p>';
  }
  async function loadAgents() {
    const root = $("#agent-list"); root.replaceChildren();
    const items = await request("/agents");
    for (const item of items || []) {
      const options = { Draft: ["Testing"], Testing: ["Approved", "Draft"], Approved: ["Deprecated"], Deprecated: ["Approved", "Retired"], Retired: [] }[item.status] || [];
      root.append(card(`${item.name} · v${item.version}`, item.status, item.description,
        options.map((status) => [status, async () => { await request(`/agents/${item.id}/status`, { method: "POST", body: JSON.stringify({ status }) }); await loadAgents(); }])));
    }
    if (!items?.length) root.innerHTML = '<p class="empty">No catalog entries.</p>';
  }
  async function loadEvidence() {
    const root = $("#evidence-list"); root.replaceChildren();
    const items = await request("/evidence");
    for (const item of items || []) root.append(card(item.sourceRef, item.type, `${item.contentHash} · ${item.length} bytes · ${item.capturedAt}`));
    if (!items?.length) root.innerHTML = '<p class="empty">No evidence captured.</p>';
  }
  async function exportAudit() {
    const headers = new Headers();
    if (credentials.token) headers.set("Authorization", `Bearer ${credentials.token}`);
    else if (credentials.actor) headers.set("X-Actor-Id", credentials.actor);
    const response = await fetch("/api/v1/audit/export", { headers });
    if (!response.ok) throw new Error(`${response.status}: ${(await response.text()).slice(0, 250)}`);
    const url = URL.createObjectURL(await response.blob());
    const link = document.createElement("a"); link.href = url; link.download = "audit-export.csv"; link.click();
    URL.revokeObjectURL(url);
  }
  async function refreshAll() {
    $("#connection").textContent = "Connecting";
    try { await loadWork(); $("#connection").textContent = "Connected"; message(""); }
    catch (error) { $("#connection").textContent = "Unavailable"; message(error.message); }
  }
  $("#connect").addEventListener("click", async () => {
    credentials = { actor: $("#actor").value.trim(), token: $("#token").value.trim() };
    await refreshAll();
  });
  $("#disconnect").addEventListener("click", () => { credentials = { actor: "", token: "" }; $("#token").value = ""; $("#connection").textContent = "Disconnected"; });
  $("#refresh-work").addEventListener("click", () => loadWork().catch((e) => message(e.message)));
  $("#refresh-approvals").addEventListener("click", () => loadApprovals().catch((e) => message(e.message)));
  $("#refresh-agents").addEventListener("click", () => loadAgents().catch((e) => message(e.message)));
  $("#refresh-evidence").addEventListener("click", () => loadEvidence().catch((e) => message(e.message)));
  $("#audit-export").addEventListener("click", () => exportAudit().catch((e) => message(e.message)));
  document.querySelectorAll(".tab").forEach((tab) => tab.addEventListener("click", () => {
    document.querySelectorAll(".tab").forEach((t) => t.classList.toggle("selected", t === tab));
    document.querySelectorAll(".view").forEach((view) => view.classList.toggle("hidden", view.id !== tab.dataset.view));
  }));
  $("#create-work").addEventListener("submit", async (event) => {
    event.preventDefault();
    const data = new FormData(event.currentTarget);
    try {
      await request("/work-items", { method: "POST", headers: { "Idempotency-Key": crypto.randomUUID() }, body: JSON.stringify({
        tenantId: data.get("tenantId"), title: data.get("title"), objective: data.get("objective"), expectedOutcome: data.get("expectedOutcome"),
        projectId: data.get("projectId") || null,
        acceptanceCriteria: String(data.get("criteria")).split("\n").map((x) => x.trim()).filter(Boolean)
      }) });
      event.currentTarget.reset(); await loadWork(); message("Work item created.");
    } catch (error) { message(error.message); }
  });
  $("#create-agent").addEventListener("submit", async (event) => {
    event.preventDefault(); const data = new FormData(event.currentTarget);
    try { await request("/agents", { method: "POST", body: JSON.stringify(Object.fromEntries(data)) }); event.currentTarget.reset(); await loadAgents(); }
    catch (error) { message(error.message); }
  });
  $("#upload-evidence").addEventListener("submit", async (event) => {
    event.preventDefault(); const data = new FormData(event.currentTarget);
    try {
      await request("/evidence", { method: "POST", body: JSON.stringify({ name: data.get("name"), sourceRef: data.get("sourceRef"),
        mediaType: "text/plain", base64Content: btoa(unescape(encodeURIComponent(data.get("content")))) }) });
      event.currentTarget.reset(); await loadEvidence();
    } catch (error) { message(error.message); }
  });
  $("#project-dashboard").addEventListener("submit", async (event) => {
    event.preventDefault(); const data = new FormData(event.currentTarget);
    const tenant = data.get("tenantId") ? `?tenantId=${encodeURIComponent(data.get("tenantId"))}` : "";
    try {
      const dashboard = await request(`/projects/${encodeURIComponent(data.get("projectId"))}/dashboard${tenant}`);
      const root = $("#project-summary"); root.replaceChildren();
      root.append(card(`Project ${dashboard.projectId}`, `${dashboard.total} work item(s)`, "Status totals"));
      for (const [status, count] of Object.entries(dashboard.byState)) root.append(card(status, `${count} item(s)`, "Current work-item state"));
    } catch (error) { message(error.message); }
  });
})();
