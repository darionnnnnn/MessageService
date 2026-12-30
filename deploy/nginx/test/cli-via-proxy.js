// 測「Edge → nginx → EdgeProxy」：假 EdgeProxy（https，憑證鏈含兩層中繼）與 6 條請求在同一支程式裡。
// site.conf：DNS=127.0.0.1（先跑 fake.js）、$ms_lineproxy_backend=https://up.test:9443、啟用 line-via-proxy.conf。
// 工作目錄要有 chain/up-chain.pem、chain/up.key（SAN=up.test），根憑證接在 certs/ca-bundle.pem。
// 用法：VIEWER_IP=<本機另一個 IP> PORT=8446 node cli-via-proxy.js；全部通過時結束碼 0
const https=require('https'),fs=require('fs');const V=process.env.VIEWER_IP,E='127.0.0.1',PORT=+(process.env.PORT||8446);let last=null;
const up=https.createServer({cert:fs.readFileSync('chain/up-chain.pem'),key:fs.readFileSync('chain/up.key')},(q,r)=>{last={m:q.method,u:q.url,h:q.headers};r.end('ok')});
const go=(ip,method,path)=>new Promise(r=>{last=null;const q=https.request({host:ip,localAddress:ip,port:PORT,method,path,servername:'bot.example.com',rejectUnauthorized:false,headers:{Host:'bot.example.com',Authorization:'Bearer T','X-Forwarded-For':'9.9.9.9',Cookie:'a=b'}},s=>{s.resume();s.on('end',()=>r([s.statusCode,last]))});q.on('error',e=>r([e.code,last]));q.end()});
up.listen(9443,'127.0.0.1',async()=>{let bad=0;const t=async(n,a,want,check=()=>true)=>{const [c,l]=await go(...a);const ok=c===want&&(want===200?!!l&&check(l):!l);if(!ok)bad++;console.log(`${ok?'ok  ':'FAIL'} ${n} => ${c} ${l?l.m+' '+l.u:'(後端沒收到)'}`)};
await t('Edge 放行，路徑與查詢字串原樣，只帶 Authorization',[E,'GET','/line/api/v2/bot/group/C1?x=%2F'],200,l=>l.u==='/line/api/v2/bot/group/C1?x=%2F'&&l.h.authorization==='Bearer T'&&!l.h['x-forwarded-for']&&!l.h.cookie);
await t('圖片路徑',[E,'GET','/line/image/profile.line-scdn.net/x'],200);await t('Edge 查代理狀態',[E,'GET','/proxy-admin/errors'],200);
await t('不是 Edge',[V,'GET','/line/api/v2/bot/info'],403);await t('不是 Edge 查狀態',[V,'GET','/proxy-admin/errors'],403);await t('不是 GET',[E,'POST','/line/api/v2/bot/message/push'],405);
up.close();process.exit(bad?1:0)});
