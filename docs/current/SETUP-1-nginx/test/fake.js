// 測試用假環境：DNS（127.0.0.1:53）、假 LINE 上游（127.0.0.1:443）、回聲後端（9101 webhook、9102 檢視端）。
// 工作目錄要有 certs/up-key.pem 與 certs/up-chain.pem：自簽測試 CA 簽發，SAN 含 api.line.me、api-data.line.me、*.line-scdn.net。
// 四分鐘後自動結束。用法：node fake.js
const dgram=require('dgram'),https=require('https'),http=require('http'),fs=require('fs');const L=[];const log=o=>L.push(o);
const d=dgram.createSocket('udp4');d.on('message',(m,r)=>{let i=12,n=[];while(m[i]){n.push(m.slice(i+1,i+1+m[i]).toString());i+=m[i]+1}const q=m.slice(12,i+5),t=m.readUInt16BE(i+1),name=n.join('.');log({dns:name,t});
 const h=Buffer.from(m.slice(0,12));h.writeUInt16BE(0x8180,2);h.writeUInt16BE(1,4);h.writeUInt16BE(t===1?1:0,6);h.writeUInt32BE(0,8);
 const a=Buffer.from([0xc0,12,0,1,0,1,0,0,0,60,0,4,127,0,0,1]);d.send(t===1?Buffer.concat([h,q,a]):Buffer.concat([h,q]),r.port,r.address)});d.bind(53,'127.0.0.1');
const big=Buffer.alloc(3e6,65);
const H=(who)=>(q,s)=>{let b=0;q.on('data',c=>b+=c.length);q.on('end',()=>{if(q.url==='/__log'){s.end(JSON.stringify(L.splice(0)));return}
 log({who,sni:q.socket.servername,m:q.method,u:q.url,h:q.headers,b});
 if(q.url.includes('/redir')){s.writeHead(302,{location:'https://evil.example/x'});return s.end()}
 if(q.url.includes('/big')){const r=/bytes=(\d+)-(\d+)/.exec(q.headers.range||'');if(r){const x=big.slice(+r[1],+r[2]+1);s.writeHead(206,{'content-range':`bytes ${r[1]}-${r[2]}/${big.length}`,'content-length':x.length});return s.end(x)}s.writeHead(200,{'content-length':big.length});return s.end(big)}
 if(q.url.includes('/slow')){setTimeout(()=>s.end('slow'),3000);return}
 s.setHeader('content-type','application/json');s.end(JSON.stringify({ok:1}))})};
https.createServer({key:fs.readFileSync('certs/up-key.pem'),cert:fs.readFileSync('certs/up-chain.pem')},H('LINE')).listen(443,'127.0.0.1');
http.createServer(H('webhook')).listen(9101,'127.0.0.1');http.createServer(H('viewer')).listen(9102,'127.0.0.1');
setTimeout(()=>process.exit(),240000);
