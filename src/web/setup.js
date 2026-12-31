'use strict';
fetch('/info', { cache: 'no-store' }).then((r) => r.json()).then((i) => {
  const onPc = i.ips.length > 0;
  document.getElementById('openApp').href = `https://${onPc ? i.ips[0] : location.hostname}:${i.httpsPort}/`;
  document.getElementById('pc').hidden = !onPc;
  if (onPc) document.getElementById('pcAddr').textContent = `http://${i.ips[0]}:${i.httpPort}`;
});
