const bytes = async blob => new Uint8Array(await blob.arrayBuffer());
const xml = value => value.replace(/[&<>"']/g,c => ({"&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;","'":"&apos;"})[c]);
const check = (ok,msg) => { if (!ok) throw Error(msg); };
const maxSize = 20*1024**2;
async function zip(entries,docx = false) {
  const {zipSync} = await import("./codecs/zip.mjs");
  const data = Object.create(null);
  let size = 0;
  for (const {path,blob} of entries) {
    check((size+=blob?.size || 0)<=maxSize,"Archive too large.");
    const name = blob ? path : path + "/";
    check(!name.startsWith("/") && !name.includes("\\") && !name.split("/").includes(".."),"Invalid archive path.");
    data[name] = blob ? await bytes(blob) : new Uint8Array();
  }
  return new Blob([zipSync(data,{level:4})],{type:docx ?
    "application/vnd.openxmlformats-officedocument.wordprocessingml.document" : "application/zip"});
}
async function docText(blob) {
  const {unzipSync} = await import("./codecs/zip.mjs");
  const name = "word/document.xml";
  let found = false;
  const data = unzipSync(await bytes(blob),{filter:f => {
    if (f.name !== name) return false;
    check(!found && f.originalSize <= 8*1024**2,"Invalid or oversized Word document.");
    found=true; return true;
  }})[name];
  check(data?.length && data.length<=8*1024**2,"Cannot read Word document.");
  const entities = {amp:"&",lt:"<",gt:">",apos:"'",quot:'"'};
  return new TextDecoder().decode(data).replace(/<\/w:p>|<w:br\b[^>]*>/g,"\n").replace(/<w:tab\b[^>]*>/g,"\t")
    .replace(/<[^>]*>/g,"").replace(/&(amp|lt|gt|apos|quot);/g,(_,name)=>entities[name]).trim();
}
async function illustration(image) {
  const bitmap = await createImageBitmap(image.blob);
  const {width,height} = bitmap;
  bitmap.close();
  check(width*height<=24000000 && width*height>0,"Use an image under 24 megapixels.");
  const ratio = Math.min(460/width,540/height,1);
  return {width:Math.round(width*ratio),height:Math.round(height*ratio)};
}
async function blocks(content,images) {
  check(typeof content === "string" && content.length>0 && content.length<200000,"Supply report text in text.");
  const result = [];
  for (const line of content.split(/\r?\n/)) {
    const picture = /^!\[([^\]]*)\]\(([^)]+)\)$/.exec(line.trim());
    if (picture) {
      const image = images.find(i => i.path === picture[2] || i.path.slice(1) === picture[2]);
      check(image && /^image\/(png|jpeg)$/.test(image.blob.type),"Use ![caption](/image.png) on a separate line with a PNG or JPEG.");
      result.push({image,...await illustration(image),caption:picture[1]});
    } else if (/^\|.+\|$/.test(line)) {
      if (/^[| :\-]+$/.test(line)) continue;
      if (!result.at(-1)?.rows) result.push({rows:[]});
      result.at(-1).rows.push(line.slice(1,-1).split("|").map(s=>s.trim()));
    } else result.push({title:/^#{1,3} /.test(line),text:line.replace(/^#{1,3} /,"").replace(/^- /,"• ")});
  }
  return result;
}
async function word(items) {
  const entries=[], add=(path,value)=>entries.push({path,blob:new Blob([value])});
  const rel="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
  const relationships = rows => '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'+rows+'</Relationships>';
  add("[Content_Types].xml",'<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'+
    '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'+
    '<Default Extension="png" ContentType="image/png"/><Default Extension="jpeg" ContentType="image/jpeg"/>'+
    '<Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>');
  add("_rels/.rels",relationships('<Relationship Id="r1" Type="'+rel+'/officeDocument" Target="word/document.xml"/>'));
  let body="", links="", count=0;
  const para=(text,title)=>'<w:p><w:pPr><w:spacing w:after="120"/></w:pPr><w:r><w:rPr>'+
    (title?'<w:b/><w:color w:val="186650"/><w:sz w:val="32"/>':'<w:sz w:val="22"/>')+
    '</w:rPr><w:t xml:space="preserve">'+xml(text)+'</w:t></w:r></w:p>';
  for (const item of items) {
    if (item.image) {
      const id=++count, name="media/image"+id+"."+item.image.blob.type.split("/")[1];
      entries.push({path:"word/"+name,blob:item.image.blob});
      links+='<Relationship Id="r'+id+'" Type="'+rel+'/image" Target="'+name+'"/>';
      const extent=' cx="'+item.width*12700+'" cy="'+item.height*12700+'"/>';
      body+='<w:p><w:r><w:drawing><wp:inline><wp:extent'+extent+'<wp:docPr id="'+id+'" name="Image '+id+'"/>'+
        '<a:graphic><a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/picture"><pic:pic>'+
        '<pic:nvPicPr><pic:cNvPr id="'+id+'" name="Illustration"/><pic:cNvPicPr/></pic:nvPicPr>'+
        '<pic:blipFill><a:blip r:embed="r'+id+'"/><a:stretch><a:fillRect/></a:stretch></pic:blipFill>'+
        '<pic:spPr><a:xfrm><a:off x="0" y="0"/><a:ext'+extent+'</a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></pic:spPr>'+
        '</pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p>';
      if(item.caption) body+=para(item.caption);
    } else if(item.rows) {
      const cols=Math.max(...item.rows.map(r=>r.length));
      check(cols<=24,"Use at most 24 columns.");
      body+='<w:tbl><w:tblPr><w:tblW w:w="5000" w:type="pct"/></w:tblPr><w:tblGrid>'+
        ('<w:gridCol w:w="'+Math.floor(9000/cols)+'"/>').repeat(cols)+'</w:tblGrid>'+
        item.rows.map((row,i)=>'<w:tr>'+row.map(c=>'<w:tc><w:tcPr><w:shd w:fill="'+(i?"F4F6F5":"DEEFE7")+'"/></w:tcPr>'+para(c)+'</w:tc>').join("")+'</w:tr>').join("")+'</w:tbl><w:p/>';
    } else body+=para(item.text,item.title);
  }
  add("word/_rels/document.xml.rels",relationships(links));
  add("word/document.xml",'<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" xmlns:r="'+rel+
    '" xmlns:wp="http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:pic="http://schemas.openxmlformats.org/drawingml/2006/picture"><w:body>'+
    body+'<w:sectPr><w:pgMar w:top="1080" w:bottom="1080" w:left="1080" w:right="1080"/></w:sectPr></w:body></w:document>');
  return zip(entries,true);
}
async function pdf({action,blob,values,offset=0},items) {
  const {PDFDocument,StandardFonts,rgb} = await import("./codecs/forms.mjs");
  const doc = blob ? await PDFDocument.load(await bytes(blob),{updateMetadata:false}) : await PDFDocument.create();
  if (blob) {
    const form = doc.getForm();
    check(!form.hasXFA(),"XFA forms are unsupported.");
    const fields = form.getFields();
    check(fields.length && fields.length <= 2000,"No supported fields or too many fields.");
    const type = f => f.setText?"text":f.check?"checkbox":f.select?"choice":"unsupported";
    if (action==="fields") return {count:fields.length,fields:fields.slice(offset,offset+25).map(f =>
      [f.getName(),type(f),f.getOptions?.().slice(0,20) ?? f.getText?.() ?? f.isChecked?.() ?? null])};
    check(values && typeof values==="object" && Object.keys(values).length,"Provide values keyed by field name.");
    for(const [key,value] of Object.entries(values)) {
      const f = form.getFieldMaybe(key);
      check(f && !f.isReadOnly(),"Unknown or read-only field. Inspect fields first.");
      if (f.setText && typeof value==="string") f.setText(value);
      else if(f.check && typeof value==="boolean") value ? f.check() : f.uncheck();
      else if(f.select && f.getOptions().includes(value)) f.select(value);
      else throw Error("Check field type and value for "+key.slice(0,80));
    }
  } else {
    const regular=await doc.embedFont(StandardFonts.Helvetica), bold=await doc.embedFont(StandardFonts.HelveticaBold);
    let page,y=0;
    const space = height => {
      if(y-height<52) { page=doc.addPage([612,792]); y=738; }
      y-=height;
    };
    const line = (text,title=false,x=64,width=484) => {
      const font=title?bold:regular,size=title?17:11;
      let row="",length=0;
      for(const part of text.split(/(\s+|.{60})/).filter(Boolean)){
        const n=font.widthOfTextAtSize(part,size);
        if (length+n>width && row) { space(size+5); page.drawText(row,{x,y,font,size}); row="";length=0; }
        row+=part;length+=n;
      }
      space(size+5); page.drawText(row,{x,y,font,size,color:title?rgb(.08,.38,.3):rgb(.1,.13,.13)}); y-=5;
    };
    for(const item of items) {
      if(item.image) {
        const b=await bytes(item.image.blob);
        const image=await (item.image.blob.type==="image/png"?doc.embedPng(b):doc.embedJpg(b));
        space(item.height+10); page.drawImage(image,{x:64,y,width:item.width,height:item.height});
        if(item.caption) line(item.caption);
      } else if (item.rows) {
        for (const row of item.rows) line(row.join("     |     "));
      } else line(item.text,item.title);
    }
  }
  return new Blob([await doc.save()],{type:"application/pdf"});
}
async function run(job) {
  if(job.action==="contents") {
    const {unzipSync}=await import("./codecs/zip.mjs"), names=[];
    unzipSync(await bytes(job.blob),{filter:f=>{ if(names.length<5) names.push(f.name.slice(0,60)); return false; }});
    return names.join(" · ");
  }
  if(job.action==="zip") return zip(job.entries);
  if(job.action==="text") return docText(job.blob);
  if(job.action==="create") {
    const parts=await blocks(job.text,job.images);
    return job.word?word(parts):pdf(job,parts);
  }
  return pdf(job);
}
self.onmessage = async ({data}) => {
  try { self.postMessage({value:await run(data)}); }
  catch(e) { self.postMessage({error:String(e.message).slice(0,180)}); }
};
