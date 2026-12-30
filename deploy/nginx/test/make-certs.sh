#!/bin/sh
# 產生測試用憑證，只給 run.ps1 用，不可用在正式主機。用法：sh make-certs.sh <輸出目錄>
#   certs/site-*.pem     nginx 對外憑證（bot.example.com，自簽）
#   certs/up-*.pem       假 LINE 上游（由測試 CA 簽發）
#   certs/ca-bundle.pem  測試 CA
#   chain/up-chain.pem、up.key、root.pem   假 EdgeProxy（up.test），憑證鏈含兩層中繼
set -eu
mkdir -p "$1/certs" "$1/chain"; cd "$1"; T=$(mktemp -d); trap 'rm -rf "$T"' EXIT
CA='basicConstraints=critical,CA:TRUE'
new() { # 輸出名 CN 副檔名設定 [簽發者]
  openssl req -newkey rsa:2048 -nodes -keyout "$T/$1.key" -out "$T/$1.csr" -subj "/CN=$2" 2>/dev/null
  printf '%s\n' "$3" > "$T/$1.ext"
  if [ $# -gt 3 ]; then set -- "$@" -CA "$T/$4.pem" -CAkey "$T/$4.key" -CAcreateserial; else set -- "$@" x -signkey "$T/$1.key"; fi
  n=$1; shift 4; openssl x509 -req -in "$T/$n.csr" -days 30 -extfile "$T/$n.ext" -out "$T/$n.pem" "$@" 2>/dev/null
}
new site bot.example.com 'subjectAltName=DNS:bot.example.com'
new ca   'Test CA'       "$CA"
new up   api.line.me     'subjectAltName=DNS:api.line.me,DNS:api-data.line.me,DNS:*.line-scdn.net' ca
new root 'Test Root'     "$CA"
new i1   'Test Mid 1'    "$CA" root
new i2   'Test Mid 2'    "$CA" i1
new leaf up.test         'subjectAltName=DNS:up.test' i2
cp "$T/site.pem" certs/site-chain.pem; cp "$T/site.key" certs/site-key.pem
cat "$T/up.pem" "$T/ca.pem" > certs/up-chain.pem; cp "$T/up.key" certs/up-key.pem; cp "$T/ca.pem" certs/ca-bundle.pem
cat "$T/leaf.pem" "$T/i2.pem" "$T/i1.pem" > chain/up-chain.pem; cp "$T/leaf.key" chain/up.key; cp "$T/root.pem" chain/root.pem
