"""Offline Webchat acceptance. Requires Python Playwright, Edge and PyMuPDF."""
import base64
import io
import json
import os
from pathlib import Path
import threading
import wave
import zipfile
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from xml.etree import ElementTree
import pymupdf
from playwright.sync_api import sync_playwright, expect

ROOT = Path(__file__).resolve().parents[2] / 'src/Mango/wwwroot'
sample = pymupdf.Pixmap(pymupdf.csRGB, (0, 0, 16, 16), False)
sample.clear_with(130)
PNG = base64.b64encode(sample.tobytes("png")).decode()
requests, actions, assets = [], [], []
models = [dict(id=m, capabilities=['chat', 'tools', 'vision'], context_size=16384, input_modalities=['text', 'image'])
          for m in ('Peach', 'Plum')] + [dict(id='Paint', capabilities=['images']), dict(id='Voice', capabilities=['speech'])]


class Fixture(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def reply(self, data, kind='application/json', compressed=False):
        self.send_response(200)
        self.send_header('Content-Type', kind)
        self.send_header('Content-Security-Policy', "default-src 'none'; connect-src 'self'; script-src 'self'; "
                         "style-src 'self'; img-src 'self' blob:; media-src blob:; form-action 'none'; base-uri 'none'")
        if self.path.startswith('/v1/'):
            self.send_header('Mango-Scopes', 'chat,images,speech,imageinput')
        if compressed:
            self.send_header('Content-Encoding', 'gzip')
        self.end_headers()
        self.wfile.write(data if isinstance(data, bytes) else json.dumps(data).encode())

    def do_GET(self):
        if self.path == '/v1/models':
            return self.reply(dict(data=models))
        path = self.path.lstrip('/')
        if not path:
            data = (ROOT/'webchat/index.html').read_text('utf-8').replace('<html ', '<html data-website data-locked ')
            return self.reply(data.encode(), 'text/html; charset=utf-8')
        if '..' in path or '\\' in path:
            return self.send_error(400)
        asset = ROOT/'webchat'/path
        gz = path.startswith('codecs/')
        if gz:
            asset = Path(str(asset)+'.gz')
        elif not asset.is_file():
            asset = ROOT/path
        if not asset.is_file():
            return self.send_error(404)
        assets.append(path)
        kind = {'.css':'text/css', '.svg':'image/svg+xml'}.get(asset.suffix,'text/javascript')
        return self.reply(asset.read_bytes(), kind, gz)

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
        assert 'fixture-credential' not in json.dumps(body)
        if self.path == '/v1/images/generations':
            assert body['model'] == 'Paint'
            return self.reply(dict(data=[dict(b64_json=PNG)]))
        if self.path == '/v1/audio/speech':
            assert body['model'] == 'Voice'
            buf=io.BytesIO()
            with wave.open(buf,'wb') as f:
                f.setparams((1,2,8000,0,'NONE',''))
                f.writeframes(bytes(16000))
            return self.reply(buf.getvalue(),'audio/wav')
        assert self.path == '/v1/chat/completions'
        requests.append(body)
        action = actions.pop(0) if actions else 'Plain reply'
        if isinstance(action,str):
            msg={'content':action}
        else:
            name, args = action
            msg={'tool_calls':[dict(id='c'+str(len(requests)), type='function',
                                    function=dict(name=name, arguments=json.dumps(args)))]}
        response = [dict(choices=[dict(delta=msg)]), dict(usage=dict(prompt_tokens=25,completion_tokens=7))]
        self.reply((''.join('data: '+json.dumps(e)+'\n\n' for e in response)+'data: [DONE]\n\n').encode(),'text/event-stream')


def form():
    doc=pymupdf.open()
    page=doc.new_page()
    page.insert_text((36,40),'Sample form')
    widget=pymupdf.Widget()
    widget.field_name="Name"
    widget.field_type=pymupdf.PDF_WIDGET_TYPE_TEXT
    widget.rect=pymupdf.Rect(40,60,220,94)
    page.add_widget(widget)
    return doc.tobytes()


def suite(p):
    errors=[]
    p.on('pageerror', lambda e:errors.append(str(e)))
    p.set_default_timeout(8000)
    q = p.locator
    def submit(prompt):
        q('#prompt').fill(prompt)
        q('#send').click()
    def finish():
        q('#cancel').wait_for(state='hidden',timeout=40000)
        assert not errors,errors
        assert not actions,(actions, q('#feedback').text_content(), q('.activity-log').last.text_content())
        assert not q('#feedback').text_content(),q('#feedback').text_content()
    def shot(name):
        if os.environ.get('MANGO_UI_SHOTS'):
            p.screenshot(path=str(Path(os.environ['MANGO_UI_SHOTS'])/(name+'.png')))
    def download(name):
        with p.expect_download() as dl:
            q('[download="'+name+'"]').first.click()
        return dl.value.path().read_bytes()

    p.goto('http://127.0.0.1:'+str(server.server_port))
    p.evaluate("""async () => {
        const hash=await crypto.subtle.digest("SHA-256",new TextEncoder().encode("fixture-credential"));
        const dbName="mango.webchat."+Array.from(new Uint8Array(hash),n=>n.toString(16).padStart(2,"0")).join("");
        await new Promise((resolve,reject)=>{
          const req=indexedDB.open(dbName,1);
          req.onupgradeneeded=()=>{
            req.result.createObjectStore("sessions",{keyPath:"id"});
            req.result.createObjectStore("turns",{keyPath:"id"}).createIndex("session","session");
          };
          req.onsuccess=()=>{req.result.close();resolve();};req.onerror=reject;
        });
    }""")
    q('#access-key').fill('fixture-credential')
    q('#access button').click()
    q('#new-dialog [data-mode=chat]').click()
    submit('Hello')
    finish()
    assert 'tools' not in requests[0] and len(requests)==1 and 'agent.mjs' not in assets
    q('#tool-menu').click()
    for k in ['workspace','images','speech']:
        q('#tool-choices input[name='+k+']').check()
    p.keyboard.press('Escape')
    p.reload()
    expect(q('#tool-menu small')).to_have_text('3')
    q('#upload').set_input_files(dict(name="survey.pdf",mimeType="application/pdf",buffer=form()))
    actions.extend([
        ('workspace',dict(action='write',path='../oops',text='no')),
        ('workspace',dict(action='write',path='/report/notes.md',text='Orchard: 7 pears and 8 apples')),
        ('read',dict(path='/report/notes.md')),
        ('document',dict(action='fields',source='/uploads/survey.pdf')),
        ('document',dict(action='fill',source='/uploads/survey.pdf',path='/report/filled.pdf',values={'Name':'Rin'})),
        ('models',{}), ('image',dict(prompt='Orchard',model='i1')), ('speech',dict(text='A harvest',model='a1')),
        ('read',dict(path='/image-1.png')),
        ('document',dict(action='create',path='/report/summary.docx',text='# Orchard\n![Pear](/image-1.png)\n|Items|Count|\n|Pears|7|')),
        ('document',dict(action='create',path='/report/guide.pdf',text='# Orchard notes\n![Fruit](/image-1.png)\nThere are 15 pieces of fruit.')),
        ('read',dict(path='/report/summary.docx')), ('read',dict(path='/report/guide.pdf')),
        ('workspace',dict(action='zip',path='/report',to='/report.zip')),
        *[('upload',dict(path=path)) for path in ['/report/summary.docx','/report/guide.pdf','/report.zip']],
        'Completed', ('user_message',dict(text='Your harvest report is ready.'))])
    submit('Illustrate my harvest report and fill the form.')
    finish()
    print(q('.activity-log').last.inner_text(),flush=True)
    assert q('.failed').count()==2,q('.failed').all_text_contents()
    assert 'data:image/' not in json.dumps(requests[8]) and 'data:image/' in json.dumps(requests[10])
    assert 'data:image/' not in json.dumps(requests[11])
    assert '15 pieces' in json.dumps(requests[14])
    assert q('.delivery').count()==5
    assert q('.delivery img').evaluate('async i=>{await i.decode();return i.width>0}')
    assert download('speech-2.wav')[:4]==b'RIFF'
    with zipfile.ZipFile(io.BytesIO(download('report.zip'))) as z:
        with zipfile.ZipFile(io.BytesIO(z.read('summary.docx'))) as doc:
            assert 'word/media/image1.png' in doc.namelist()
            assert 'Pears' in ''.join(ElementTree.fromstring(doc.read('word/document.xml')).itertext())
        with pymupdf.open(stream=z.read("filled.pdf"),filetype="pdf") as pdf:
            assert next(pdf[0].widgets()).field_value=='Rin'
        with pymupdf.open(stream=z.read("guide.pdf"),filetype="pdf") as pdf:
            assert "15 pieces" in pdf[0].get_text()
    expect(q('article').last.locator('.response-info')).to_contain_text('608 tokens')
    q('.activity-log > summary').click()
    q('.failed > summary').first.click()
    expect(q('.failed pre').first).to_contain_text('Correction')
    shot('expanded')
    q('.activity-log > summary').click()
    q('#latest').evaluate("e=>e.click()")
    shot('desktop')
    p.set_viewport_size(dict(width=360,height=780))
    p.emulate_media(reduced_motion='reduce',color_scheme='dark')
    assert p.evaluate('document.documentElement.scrollWidth<=innerWidth && document.querySelector("#scroll").scrollWidth<=innerWidth')
    shot('narrow')
    p.set_viewport_size(dict(width=1240,height=860))
    q('[aria-label="Edit reply"]').last.click()
    q('#edit-text').fill('Corrected harvest.')
    q('#edit-apply').click()
    expect(q('.response-info').last).to_contain_text('Edited')
    q('#model').select_option('Plum')
    actions.append(('user_message',dict(text='Follow-up')))
    submit('What did you write?')
    finish()
    assert requests[-1]['model']=='Plum'
    text=json.dumps(requests[-1])
    assert 'Corrected harvest.' in text and 'Your harvest report is ready' not in text and 'editedAt' not in text
    q('[aria-label="Fork conversation"]').last.click()
    expect(q('#sessions .thread-row')).to_have_count(2)
    submit('New workspace')
    q('#replace-dialog [value=cancel]').click()
    expect(q('#prompt')).to_have_value('New workspace')
    actions.append(('user_message',dict(text='Replaced')))
    q('#send').click()
    q('#replace-dialog [value=apply]').click()
    finish()
    q('#sessions .entry').last.click()
    expect(q('.delivery small').first).to_have_text('Expired')
    actions.append(('user_message',dict(text='Reset confirmed')))
    submit('Continue')
    q('#replace-dialog [value=apply]').click()
    finish()
    assert 'Workspace reset' in requests[-1]['messages'][0]['content']
    q('#preferences').click()
    q('#settings-dialog input[name=single]').uncheck()
    q('#settings-dialog input[name=retries]').fill('1')
    q('#settings-dialog .dialog-actions button').last.click()
    actions.append(('user_message',dict(text='Edited input accepted')))
    q('[aria-label="Edit and fork"]').last.click()
    q('#edit-text').fill('Different ending')
    q('#edit-apply').click()
    expect(q('#sessions .thread-row')).to_have_count(3)
    finish()
    assert requests[-1]['messages'][-1]['content']=='Different ending'
    assert 'Reset confirmed' not in json.dumps(requests[-1])
    models.pop()
    p.reload()
    expect(q('#tool-menu small')).to_have_text('2')
    assert not q('#tool-choices input[name=speech]').count()
    assert p.evaluate("database.version") == 2
    assert p.evaluate("""async () => {
      const {openSpace,put}=await import('/workspace.mjs');
      const tab=await new Promise(resolve=>{
        const req=indexedDB.open(database.name);
        req.onsuccess=()=>resolve(req.result);
      });
      const first=await openSpace(database,'test-tab',[],false);
      const second=await openSpace(tab,'test-tab',[],false);
      tab.close();
      try { await first.save(put([],'file',new Blob(['stale'])));return false; }
      catch(e) {return e.name==='InvalidStateError' && second.files.length===0;}
    }""")
    # Hold an agent request open to change the next model and stop the original.
    held=[]
    p.route('**/v1/chat/completions',lambda r: held.append(r))
    with p.expect_request('**/v1/chat/completions') as pending:
        submit('Pending test')
    original=pending.value.post_data_json['model']
    new='Plum' if original=='Peach' else 'Peach'
    q('#model').select_option(new)
    q('#cancel').click()
    expect(q('#feedback')).to_have_text('Generation stopped.')
    held[0].abort()
    p.unroute('**/v1/chat/completions')
    actions.append(('user_message',dict(text='Next model')))
    submit('New selection')
    finish()
    assert requests[-1]['model']==new
    assert not errors,errors
    print('Document, generation, correction, quota lifecycle, fork, edit and preview checks passed.')


if __name__=='__main__':
    with ThreadingHTTPServer(('127.0.0.1',0), Fixture) as server, sync_playwright() as pw:
        threading.Thread(target=server.serve_forever,daemon=True).start()
        browser=pw.chromium.launch(channel='msedge')
        try:
            suite(browser.new_page(viewport=dict(width=1240,height=860)))
        finally:
            browser.close()
            server.shutdown()
