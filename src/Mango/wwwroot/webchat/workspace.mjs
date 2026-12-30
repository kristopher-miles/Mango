// A workspace is a bounded manifest of immutable Blobs. Never resolve a path against the OS.
export const LIMIT = 20 * 1024 * 1024;
const text = new TextEncoder();
const invalid = message => { throw new Error(message); };
export function pathOf(input, root = false) {
  if (typeof input !== "string" || input.length > 240 || /[\\:*?"<>|\x00-\x1f\x7f\u202a-\u202e\u2066-\u2069]/.test(input))
    invalid("Use a virtual path such as /report.txt.");
  if (input === "/" && root) return input;
  const parts = input.replace(/^\//,"").replace(/\/$/,"").split("/");
  if (parts.length > 16 || parts.some(p => !p.trim() || p !== p.trim() || p.endsWith(".") ||
    /^(con|prn|aux|nul|com\d|lpt\d)(\.|$)/i.test(p)))
    invalid("Use simple names under / without . or ..");
  return "/" + parts.join("/");
}
export const bytes = files => files.reduce((n,f) => n + (f.blob?.size || 0) + text.encode(f.path).length + 32, 0);
export function validate(files) {
  if (files.length > 512 || bytes(files) > LIMIT) invalid("Workspace full (20 MiB or 512 entries). Remove unused files first.");
  const names = new Set(files.map(f => f.path));
  if (names.size !== files.length) invalid("Name already exists. Choose another path.");
  for (const file of files) {
    pathOf(file.path);
    if (file.blob && files.some(f => f.path.startsWith(file.path + "/"))) invalid("A file cannot contain other files.");
  }
}
function parents(files, target) {
  for (let i = target.indexOf("/",1); i > 0; i = target.indexOf("/",i+1)) {
    const path = target.slice(0,i);
    if (!files.some(f => f.path === path)) files.push({path});
  }
}
export function put(files, name, blob, overwrite = false) {
  const path = pathOf(name), prior = files.find(f => f.path === path);
  if (prior && (!overwrite || !prior.blob || !blob)) invalid("Path exists. Use another name or write to a file.");
  const next = files.filter(f => f !== prior);
  parents(next,path);
  next.push({path,blob,id:crypto.getRandomValues(new Uint32Array(3)).join("-")});
  validate(next);
  return next;
}
export function unique(files, name) {
  let path = pathOf(name);
  for (let i=2;files.some(f => f.path === path);i++) path = pathOf(name.replace(/(\.[^./]+)?$/, "-" + i + "$&"));
  return path;
}
export async function archive(files, root = "/", signal) {
  const prefix = root === "/" ? root : root + "/";
  const entries = files.filter(f => f.path.startsWith(prefix)).map(f => ({...f,path:f.path.slice(prefix.length)}));
  if (!entries.length) invalid("Select a folder with files.");
  return (await import("./formats.mjs")).convert({action:"zip",entries}, signal);
}
function change(db, apply, signal, session, readOnly=false) {
  return new Promise((resolve,reject) => {
    signal?.throwIfAborted();
    const tx = db.transaction("spaces",readOnly?"readonly":"readwrite"), spaces = tx.objectStore("spaces");
    let error, value;
    const stop = () => { try { tx.abort(); } catch {} };
    signal?.addEventListener("abort",stop,{once:true});
    const done = () => signal?.removeEventListener("abort",stop);
    tx.oncomplete = () => { done(); resolve(value); };
    tx.onabort = () => { done(); reject(error || tx.error || new Error("Workspace changed. Try again.")); };
    const req = session?spaces.get(session):spaces.getAll();
    req.onsuccess = () => {
      try { signal?.throwIfAborted(); value = apply(spaces,req.result); }
      catch (e) { error=e; tx.abort(); }
    };
  });
}
export const revision = rows => JSON.stringify(rows.map(r => [r.session,r.generation,r.version]));
export async function openSpace(db,session,uploads,single,confirm,signal) {
  const rows = await change(db,(_,rows) => rows,signal,null,true), old = rows.find(r => r.session === session);
  const replace = single ? rows.filter(r => r !== old) : [];
  const space = old || {session,generation:crypto.getRandomValues(new Uint32Array(4)).join("-"),version:0,files:[]};
  const added = [];
  for (const file of uploads) {
    const path = unique(space.files,"/uploads/"+file.name);
    space.files = put(space.files,path,file);
    added.push(path);
  }
  if (replace.length && !await confirm(replace)) return null;
  await change(db,(table,current) => {
    if (revision(rows) !== revision(current)) invalid("Another tab changed a workspace. Try again.");
    for (const other of replace) table.delete(other.session);
    space.version++;
    table.put(space);
  },signal);
  function assertCurrent(_,row) {
    if (row?.generation !== space.generation || row.version !== space.version)
      throw new DOMException("Workspace replaced or updated in another tab. Reopen this conversation.","InvalidStateError");
  }
  return {
    generation:space.generation, added, reset:!old,
    current:() => change(db,assertCurrent,signal,session,true),
    get files() { return space.files; },
    find(name) {
      const path = pathOf(name);
      return space.files.find(f => f.path === path) || invalid("No such path. List / first.");
    },
    async save(next) {
      validate(next);
      await change(db,(table,row) => {
        assertCurrent(table,row);
        table.put({...space,files:next,version:space.version+1});
      },signal,session);
      space.files = next; space.version++;
    }
  };
}

export async function manage(space,{action,path="/",to,text,offset=0},signal) {
  const files = space.files;
  path = pathOf(path,action === "list" || action === "zip");
  if (action === "list") {
    const rows = files.filter(f => path === "/" || f.path.startsWith(path+"/"));
    return {used:bytes(files),limit:LIMIT,count:rows.length,items:rows.slice(offset,offset+40).map(f => [f.path,f.blob?.size ?? "dir"])};
  }
  if (action === "move" || action === "remove") {
    space.find(path);
    const group = files.filter(f => f.path === path || f.path.startsWith(path + "/"));
    const rest = files.filter(f => !group.includes(f));
    if (action === "move") {
      const dest = pathOf(to);
      if (dest.startsWith(path + "/")) invalid("Cannot move a folder into itself.");
      parents(rest,dest);
      rest.push(...group.map(f => ({...f,path:dest+f.path.slice(path.length)})));
    } else if (group.length > 1) invalid("Remove files before removing this folder.");
    await space.save(rest);
    return {action,path,to};
  }
  let blob;
  if (action === "zip") {
    blob = await archive(files,path,signal);
    path = pathOf(to);
    if (!/\.zip$/i.test(path)) invalid("Use a .zip destination in to.");
  } else if (action === "write" || action === "append") {
    if (typeof text !== "string") invalid("Supply the file contents in text.");
    const old = files.find(f => f.path === path);
    if (action === "append" && old && !old.blob?.type.startsWith("text/")) invalid("Append to a text file.");
    blob = new Blob([...(action === "append" && old ? [old.blob] : []),text],{type:"text/plain"});
  } else if (action !== "mkdir") invalid("Unknown operation. Use list, mkdir, write, append, move, remove or zip.");
  await space.save(put(files,path,blob,action === "write" || action === "append"));
  return {path,size:blob?.size,free:LIMIT-bytes(space.files)};
}
