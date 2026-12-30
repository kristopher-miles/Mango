// Isolate parsers and compression from the UI. Only pass the selected data, never the database or key.
export function convert(job, signal) {
  return new Promise((resolve,reject) => {
    signal?.throwIfAborted();
    const worker = new Worker(new URL("./codec-worker.mjs",import.meta.url),{type:"module"});
    function finish(value, error) {
      clearTimeout(timer); signal?.removeEventListener("abort",abort); worker.terminate();
      if (error) reject(new Error(error)); else resolve(value);
    }
    const abort = () => finish(null,"Stopped.");
    const timer = setTimeout(() => finish(null,"Document processing timed out."),20000);
    signal?.addEventListener("abort",abort,{once:true});
    worker.onmessage = e => finish(e.data.value,e.data.error);
    worker.onerror = () => finish(null,"Document processor unavailable.");
    worker.postMessage(job);
  });
}

export async function extract(file,signal) {
  if (file.size > 20*1024**2) throw Error("Document exceeds 20 MiB.");
  if (/\.docx$/i.test(file.name)) return convert({action:"text",blob:file},signal);
  const pdf = await import("./codecs/pdf.mjs");
  pdf.GlobalWorkerOptions.workerSrc = new URL("./codecs/pdf.worker.mjs",import.meta.url).href;
  const task = pdf.getDocument({data:new Uint8Array(await file.arrayBuffer()),isEvalSupported:false,
    disableFontFace:true,useSystemFonts:false,useWasm:false,enableXfa:false,maxImageSize:0});
  const stop = () => task.destroy().catch(()=>{});
  task.onPassword = stop;
  signal?.addEventListener("abort",stop,{once:true});
  const timer = setTimeout(stop,20000);
  try {
    const doc = await task.promise;
    if (doc.numPages > 300) throw Error("Limit PDF to 300 pages.");
    const pages = [];
    let size = 0;
    for (let i=1;i<=doc.numPages;i++) {
      signal?.throwIfAborted();
      const page = await doc.getPage(i), content = await page.getTextContent();
      const text = content.items.map(item => item.str + (item.hasEOL ? "\n" : " ")).join("");
      if ((size+=text.length)>4000000) throw Error("Split this PDF into smaller files.");
      pages.push(text); page.cleanup();
    }
    if (!pages.join("").trim()) throw Error("No selectable text. Attach page images or inspect form fields.");
    return pages.join("\n");
  } finally {
    clearTimeout(timer); signal?.removeEventListener("abort",stop); stop();
  }
}
