"use strict";
function webchatAddress({ settings, interfaces }) {
  // A saved LAN listener must never silently move to a different network.
  if (["http", "https"].includes(settings.mode))
    return interfaces.find(item => item.address === settings.address)?.address || "";
  const routed = interfaces.filter(item => item.hasGateway);
  const choices = routed.length ? routed : interfaces;
  return choices.length === 1 ? choices[0].address : "";
}
if (typeof module !== "undefined") module.exports = { webchatAddress };
else document.addEventListener("DOMContentLoaded", () => {
  const form = document.querySelector("#chat-host"), fields = form.elements;
  const frame = document.querySelector("#chat-frame"), link = document.querySelector("#chat-open");
  const config = document.querySelector("#chat-config"), feedback = document.querySelector("#chat-host-status");
  const network = document.querySelector("#chat-network");
  const check = document.querySelector("#check-website");
  check.onclick = async () => {
    check.disabled = true;
    try {
      const status = await api("webchat/check", null, "POST");
      feedback.textContent = status.lockedPage && status.requiresKey ?
        "The active local upstream serves the locked page and requires a key. Check public HTTPS separately." :
        "The local upstream failed its page or authentication check.";
    } catch (error) { feedback.textContent = error.message; }
    finally { check.disabled = false; }
  };
  let expected, interfaces = [], version = 0;
  function controls() {
    const lan = ["http", "https"].includes(fields.mode.value);
    const proxy = fields.mode.value === "proxy";
    document.querySelector("#chat-website").hidden = !proxy;
    for (const name of ["hosts", "requestsPerMinute", "concurrentRequests"]) {
      fields[name].disabled = !proxy;
      fields[name].required = proxy;
    }
    document.querySelector("#chat-upstream").textContent =
      `Forward HTTPS to http://127.0.0.1:${fields.port.value} on this computer. Preserve Host and set X-Forwarded-Proto to https. All sites share these limits for generation requests.`;
    for (const name of ["address", "hostname", "certificate", "privateKey", "port"]) {
      const shown = name === "port" ? fields.mode.value !== "off" : name === "address" ? lan : fields.mode.value === "https";
      fields[name].closest("label").hidden = !shown;
      fields[name].disabled = !shown;
      fields[name].required = shown && name !== "hostname";
    }
    network.hidden = !lan;
    const selected = interfaces.find(item => item.address === fields.address.value);
    const hint = !interfaces.length ? "No private IPv4 address is available. Check your network connection." :
      selected && !selected.hasGateway && interfaces.some(item => item.hasGateway) ?
        "This adapter has no IPv4 gateway. For other devices on your LAN, check the Wi-Fi or Ethernet address." :
        "Choose the adapter on the same network as your other devices.";
    network.textContent = hint + (fields.mode.value === "http" ? " HTTP sends API keys and messages in cleartext." : "");
    document.querySelector("#chat-listen").textContent = fields.mode.value === "off" ? "Turn off Webchat" :
      link.hasAttribute("href") ? "Restart Webchat" : "Start Webchat";
  }
  function render(data) {
    expected = data.settings;
    interfaces = data.interfaces;
    fields.address.replaceChildren(new Option("Choose a network address", ""),
      ...interfaces.map(item => new Option(`${item.address} · ${item.adapter}`, item.address)));
    fields.address.value = webchatAddress(data);
    for (const [name, value] of Object.entries(expected)) if (fields[name] && name !== "address") fields[name].value = value ?? "";
    fields.hosts.value = expected.website?.hosts ?? "";
    fields.requestsPerMinute.value = expected.website?.requestsPerMinute ?? 60;
    fields.concurrentRequests.value = expected.website?.concurrentRequests ?? 4;
    const embed = !!data.origin && expected.mode !== "proxy";
    check.hidden = !data.origin || expected.mode !== "proxy";
    form.hidden = embed;
    config.disabled = !embed;
    config.setAttribute("aria-expanded", String(!form.hidden));
    feedback.textContent = data.error || "";
    link.hidden = !data.origin;
    frame.hidden = !embed;
    if (!embed) frame.removeAttribute("src");
    if (data.origin) {
      link.href = data.origin;
      link.querySelector("span").textContent = `${embed ? "Active" : "Open site"} · ${data.origin}`;
      if (embed && frame.getAttribute("src") !== data.origin) frame.src = data.origin;
    }
    else { frame.removeAttribute("src"); link.removeAttribute("href"); }
    controls();
  }
  async function load() {
    const current = ++version;
    try { const data = await api("webchat"); if (current === version) render(data); }
    catch (error) { feedback.textContent = error.message; }
  }
  fields.mode.onchange = fields.address.onchange = controls;
  fields.port.oninput = controls;
  config.onclick = () => { form.hidden = !form.hidden; config.setAttribute("aria-expanded", String(!form.hidden)); };
  form.onsubmit = async event => {
    event.preventDefault();
    const fieldset = form.querySelector("fieldset"); fieldset.disabled = true;
    const mode = fields.mode.value;
    const settings = { mode, port: Number(fields.port.value), address: fields.address.disabled ? null : fields.address.value };
    if (mode === "https") Object.assign(settings, {
      hostname: fields.hostname.value.trim() || null, certificate: fields.certificate.value, privateKey: fields.privateKey.value });
    if (mode === "proxy") settings.website = { hosts: fields.hosts.value.trim(),
      requestsPerMinute: Number(fields.requestsPerMinute.value), concurrentRequests: Number(fields.concurrentRequests.value) };
    try {
      const data = await api("webchat", { settings, expected });
      // The console's frame-src permission is bound to the configured origin at page load.
      if (mode !== "proxy" && data.origin && frame.getAttribute("src") !== data.origin) location.reload();
      else {
        render(data);
        if (data.upstream && !data.error) feedback.textContent = `Listening on ${data.upstream}. Connect your HTTPS proxy to this address.`;
      }
    } catch (error) { feedback.textContent = error.message; }
    finally { fieldset.disabled = false; }
  };
  document.addEventListener("mango:route", event => { if (event.detail.page === "webchat") load(); });
  if (route.page === "webchat") load();
});
