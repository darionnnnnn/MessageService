// 對 nginx 樣板送 63 條請求並印出「回應 :: 後端實際收到什麼」。先跑 fake.js 與 nginx。
// site.conf：DNS=127.0.0.1、webhook 後端=http://127.0.0.1:9101、檢視端後端=http://127.0.0.1:9102、
// Edge IP=127.0.0.1、檢視端網段=VIEWER_IP；443 改成 PORT（443 給假上游用）。
// 結果與 expected.txt 逐行比對（把 expected.txt 的 <VIEWER_IP> 換成實際 IP）。經 EdgeProxy 的對外請求用 cli-via-proxy.js 測。
// 用法：VIEWER_IP=<本機另一個 IP> PORT=8446 node cli.js
const tls=require('tls'),http=require('http');const V=process.env.VIEWER_IP,E='127.0.0.1';
const raw=(ip,line,{h=[],body='',sni='bot.example.com',host='bot.example.com',abort}={})=>new Promise(r=>{const s=tls.connect({host:ip,localAddress:ip,port:+(process.env.PORT||8446),servername:sni||undefined,rejectUnauthorized:false},()=>{s.write(`${line} HTTP/1.1\r\nHost: ${host}\r\nConnection: close\r\n${h.map(x=>x+'\r\n').join('')}${body?`Content-Length: ${body.length}\r\n`:''}\r\n${body}`);if(abort)setTimeout(()=>{s.destroy();r('abort')},abort)});let n=0,f='';s.on('data',c=>{n+=c.length;if(f.length<900)f+=c.toString('latin1')});s.on('end',()=>r(done()));s.on('error',e=>r(done()||e.code));s.setTimeout(9000,()=>{s.destroy();r('timeout')});const done=()=>{const m=/^HTTP\/1\.1 (\d+)/.exec(f);const l=/\r\nlocation: ([^\r]+)/i.exec(f);return (m?m[1]:'closed')+(l?' loc='+l[1]:'')+(n>5000?' bytes='+n:'')}});
const pull=()=>new Promise(r=>http.get('http://127.0.0.1:9101/__log',q=>{let b='';q.on('data',c=>b+=c);q.on('end',()=>r(JSON.parse(b)))}));
const show=(l,k=[])=>l.map(x=>x.dns?`dns:${x.dns}`:`${x.who}[${x.sni||''}] ${x.m} ${x.u} body=${x.b}`+(k.length?' '+JSON.stringify(k==='all'?x.h:Object.fromEntries(k.map(y=>[y,x.h[y]]))):'')).join(' | ')||'(no upstream)';
(async()=>{const t=async(n,p,k)=>{const r=await p;await new Promise(z=>setTimeout(z,60));console.log(`${n} => ${r} :: ${show(await pull(),k)}`)};await pull();
const evil=['X-Forwarded-For: '+V,'X-Real-IP: 1.1.1.1','Cookie: a=b'];
console.log('## webhook');
await t('post',raw(E,'POST /api/line/webhook',{h:['X-Line-Signature: SIG','Content-Type: application/json',...evil],body:'{"events":[]}'}),'all');
await t('trailing slash+case',raw(E,'POST /API/line/Webhook/',{body:'{}'}));await t('get',raw(E,'GET /api/line/webhook'));
await t('512KB',raw(E,'POST /api/line/webhook',{body:'x'.repeat(524288)}));await t('512KB+1',raw(E,'POST /api/line/webhook',{body:'x'.repeat(524289)}));
await t('client abort 300ms, backend 3s',raw(E,'POST /api/line/webhook?/slow',{body:'{}',abort:300}));
console.log('## line outbound');
await t('api',raw(E,'GET /line/api/v2/bot/group/C1/member/U1?x=1&y=%2F',{h:['Authorization: Bearer T',...evil]}),'all');
await t('data',raw(E,'GET /line/data/v2/bot/message/1/content'));await t('sticker',raw(E,'GET /line/sticker/stickershop/v1/sticker/1/android/sticker.png'));
await t('image',raw(E,'GET /line/image/profile.line-scdn.net/0hAbC-_~x'));await t('redirect untouched',raw(E,'GET /line/api/redir'));await t('big stream',raw(E,'GET /line/data/big'));
await t('not edge',raw(V,'GET /line/api/v2/bot/info'));await t('not edge+spoof',raw(V,'GET /line/api/v2/bot/info',{h:['X-Forwarded-For: 127.0.0.1']}));await t('post',raw(E,'POST /line/api/v2/bot/message/push',{body:'{}'}));
for(const h of ['evil.example','evil.example%23.line.me','evil.example%2F.line.me','evil.example%3F.line.me','a@evil.example','evil.example%40x.line.me','api.line.me:8443','api.line.me%3A8443','api.line.me.evil.example','evilline.me','line.me','.line.me','a%00.line.me','a%0d%0aX.line.me','a%5C.line.me'])await t('img '+h,raw(E,`GET /line/image/${h}/x`));
for(const p of ['/line/api/../../api/ingest/events','/line/api/..%2f..%2fx','/line/api//evil.example/x','/line/api/%0d%0aX-Evil:%201','/line/api/a%3Fb%23c%25d','/line/','/line/other/x','/line'])await t(p,raw(E,'GET '+p));
console.log('## viewer');
await t('allowed+spoof',raw(V,'GET /MSLine/?q=%2F%20a',{h:['X-Forwarded-For: 9.9.9.9','X-Forwarded-Proto: http','Range: bytes=0-1']}),['host','x-forwarded-for','x-forwarded-proto','range','x-real-ip']);
await t('denied+spoof',raw(E,'GET /',{h:['X-Forwarded-For: '+V]}));await t('range',raw(V,'GET /big',{h:['Range: bytes=10-1009']}),['range']);await t('full',raw(V,'GET /big'));
for(const p of ['/api/ingest/events','/API/Ingest','/api%2Fingest/events','/x/..%2fapi/ingest','//api//ingest','/api/./ingest','/api%5Cingest','/api\\ingest','/%u0061pi/ingest','/%2561pi/ingest','/edge-admin','/proxy-admin/errors','/api/edge/poll','/api/ingest;x/events','/api/ingest%20','/api/ingest.','/api/ingestion'])await t(p,raw(V,'GET '+p));
console.log('## server');
await t('healthz viewer',raw(V,'GET /healthz'));await t('wrong host',raw(V,'GET /',{sni:'x.test',host:'x.test'}));await t('no sni, right host',raw(V,'GET /healthz',{sni:''}));await t('no sni, ip host',raw(V,'GET /',{sni:'',host:V}));
})();
