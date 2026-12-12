"use strict";
document.addEventListener("DOMContentLoaded", () => {
  const form = document.querySelector("#chat-host"), fields = form.elements;
  const frame = document.querySelector("#chat-frame"), link = document.querySelector("#chat-open");
  const config = document.querySelector("#chat-config"), feedback = document.querySelector("#chat-host-status");
  let expected, version = 0;
  function controls() {
    const lan = ["http", "https"].includes(fields.mode.value);
    for (const name of ["address", "hostname", "certificate", "privateKey", "port"]) {
      const shown = name === "port" ? fields.mode.value !== "off" : name === "address" ? lan : fields.mode.value === "https";
      fields[name].closest("label").hidden = !shown;
      fields[name].disabled = !shown;
      fields[name].required = shown && name !== "hostname";
    }
    document.querySelector("#chat-listen").textContent = fields.mode.value === "off" ? "Turn off Webchat" :
      frame.hasAttribute("src") ? "Restart Webchat" : "Start Webchat";
  }
  function render(data) {
    expected = data.settings;
    fields.address.replaceChildren(...data.addresses.map(ip => new Option(ip, ip)));
    for (const [name, value] of Object.entries(expected)) if (fields[name] && (name !== "address" || value != null)) fields[name].value = value ?? "";
    form.hidden = !!data.origin;
    config.disabled = !data.origin;
    config.setAttribute("aria-expanded", String(!form.hidden));
    feedback.textContent = data.error || "";
    link.hidden = frame.hidden = !data.origin;
    if (data.origin) { link.href = data.origin; if (frame.getAttribute("src") !== data.origin) frame.src = data.origin; }
    else { frame.removeAttribute("src"); link.removeAttribute("href"); }
    controls();
  }
  async function load() {
    const current = ++version;
    try { const data = await api("webchat"); if (current === version) render(data); }
    catch (error) { feedback.textContent = error.message; }
  }
  fields.mode.onchange = controls;
  config.onclick = () => { form.hidden = !form.hidden; config.setAttribute("aria-expanded", String(!form.hidden)); };
  form.onsubmit = async event => {
    event.preventDefault();
    const fieldset = form.querySelector("fieldset"); fieldset.disabled = true;
    const settings = { mode: fields.mode.value, port: Number(fields.port.value), address: fields.address.value || null,
      hostname: fields.hostname.value.trim() || null, certificate: fields.certificate.value || null, privateKey: fields.privateKey.value || null };
    try {
      const data = await api("webchat", { settings, expected });
      // The console's frame-src permission is bound to the configured origin at page load.
      if (data.origin && frame.getAttribute("src") !== data.origin) location.reload();
      else render(data);
    } catch (error) { feedback.textContent = error.message; }
    finally { fieldset.disabled = false; }
  };
  document.addEventListener("mango:route", event => { if (event.detail.page === "webchat") load(); });
  if (route.page === "webchat") load();
});
