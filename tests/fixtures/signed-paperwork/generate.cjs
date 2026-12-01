/* Render authored forms and invented pen paths to flat pixels; no document text layer. */
const { chromium } = require('playwright');
const { mkdir } = require('node:fs/promises');
const { resolve, join } = require('node:path');

const WIDTH = 900;
const HEIGHT = 1100;

const readableMark = 'M 0,42 L 7,5 L 16,27 L 29,8 L 24,41 M 35,42 l 3,-1 M 45,9 l 8,32 20,-32 M 72,41 l 17,-34 9,34 M 80,29 l 15,-1 M 108,7 l -7,34 16,-1 M 140,9 l -19,0 -7,34 21,-1 M 118,26 l 15,-1';
const cursiveMark = 'M 0,45 C 10,42 24,21 30,7 C 38,-7 42,3 37,17 C 29,39 15,52 10,47 C 8,43 22,29 36,26 C 48,22 45,33 40,39 C 49,42 49,28 57,25 C 61,24 55,34 58,35 C 67,39 69,18 75,21 C 80,26 68,31 75,33 C 86,37 88,11 94,13 C 100,15 90,34 99,33 C 117,30 143,25 158,11 M 41,44 C 60,43 91,40 120,34';
const pickupMark = 'M 0,40 C 19,22 28,-3 41,2 C 54,7 42,37 24,40 C 15,42 13,34 25,28 C 47,16 50,47 59,34 C 66,25 64,17 70,21 C 75,26 68,39 76,37 C 83,35 89,23 99,23 C 103,27 96,33 107,30 C 120,28 125,17 143,14 M 39,44 Q 79,44 119,35';
const phoneMark = 'M 0,41 C 19,32 24,8 37,6 C 48,5 43,37 28,40 C 12,43 21,22 38,22 C 52,22 49,36 56,35 C 65,34 63,15 72,15 C 83,15 72,34 81,32 C 93,32 93,19 105,18 C 112,20 100,30 115,27 Q 137,25 155,12 M 42,44 Q 75,40 124,30';
const faintMark = 'M 0,30 C 11,25 22,12 29,11 C 34,12 27,28 23,32 C 26,36 35,28 42,27 C 46,28 38,36 42,36 C 48,36 49,27 54,27 C 57,26 51,35 55,34 C 64,31 69,29 75,27';

const forms = [
  { file: '01-pod-signed.png', title: 'PROOF OF DELIVERY', formNo: 'POD-T101', shipment: '000731',
    origin: 'Lantern Quay Training Depot', destination: 'Example Bay Receiving', seal: 'TR-58',
    goods: 'Training carton set', units: '8 cartons', result: 'Received in good order', print: 'M. VALE',
    recipient: 'readable', time: '10:42', date: '18 JUN 2026' },
  { file: '02-pod-scrawl.png', title: 'PROOF OF DELIVERY', formNo: 'POD-T102', shipment: '000732',
    origin: 'Lantern Quay Training Depot', destination: 'Example Bay Receiving', seal: 'TR-59',
    goods: 'Fictional shelf brackets', units: '5 cartons', result: 'Received; outer carton dented', print: '',
    recipient: 'cursive', time: '11:08', date: '18 JUN 2026', paper: '#f4f1e8' },
  { file: '03-pod-blank.png', title: 'PROOF OF DELIVERY', formNo: 'POD-T103', shipment: '000733',
    origin: 'Sketch Pier Training Annex', destination: 'Example Bay Receiving', seal: 'TR-60',
    goods: 'Empty display trays', units: '3 totes', result: 'Left at receiving desk', print: 'S. QUILL',
    stamp: true, time: '12:16', date: '18 JUN 2026' },
  { file: '04-pod-faint-fax.png', title: 'PROOF OF DELIVERY', formNo: 'POD-T104', shipment: '000734',
    origin: 'Sketch Pier Training Annex', destination: 'Example Bay Receiving', seal: 'TR-61',
    goods: 'Sample packing inserts', units: '12 cartons', result: 'Received; count entered on paper', print: '',
    recipient: 'unclear', time: '13:03', date: '18 JUN 2026', fax: true },
  { file: '05-bol-driver-only.png', title: 'BILL OF LADING', formNo: 'BOL-T105', shipment: '000735',
    origin: 'Lantern Quay Training Depot', destination: 'Example Bay Receiving', seal: 'TR-62',
    goods: 'Reusable training bins', units: '4 pallets', result: 'Carrier pickup; delivery still pending', print: '',
    driver: true, time: '07:55', date: '19 JUN 2026' },
  { file: '06-pod-phone.jpg', title: 'PROOF OF DELIVERY', formNo: 'POD-T106',
    origin: 'Lantern Quay Training Depot', destination: 'Example Bay Receiving', seal: 'TR-63',
    goods: 'Practice packaging stock', units: '6 cartons', result: 'Received at dock three', print: '',
    recipient: 'cursive', time: '09:14', date: '19 JUN 2026', phone: true },
];

function text(x, y, value, size = 22, weight = 400) {
  const escaped = value.replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;');
  return `<text x="${x}" y="${y}" font-size="${size}" font-weight="${weight}">${escaped}</text>`;
}

function line(x1, y1, x2, y2, color = '#8b9298') {
  return `<line x1="${x1}" y1="${y1}" x2="${x2}" y2="${y2}" stroke="${color}" stroke-width="1.5"/>`;
}

function pen(path, x, y, color = '#263c62', scale = 1) {
  return `<path d="${path}" transform="translate(${x} ${y}) scale(${scale})"
    fill="none" stroke="${color}" stroke-width="2.8" stroke-linejoin="round" stroke-linecap="round"/>`;
}

function formMarkup(form) {
  const mark = form.recipient === 'readable' ? pen(readableMark, 100, 784)
    : form.recipient === 'cursive'
      ? pen(form.phone ? phoneMark : cursiveMark, 100, 785, '#263c62', 1.2) + pen('M 5,45 C 28,18 63,7 111,6', 100, 785, '#637795', 1.2)
    : form.recipient === 'unclear' ? pen(faintMark, 113, 788, '#c8c4b8') : '';
  const number = form.shipment ? text(511, 237, form.shipment, 27, 700) : `
    <g filter="url(#smear)" opacity=".47">
      ${pen('M 3,6 c -7,-6 -11,19 -3,23 c 8,1 12,-19 3,-23 M 17,4 c -8,-1 -9,19 -2,25 M 31,3 l 9,5 m -1,6 l -4,15 M 47,5 c -6,1 -6,20 -1,23 M 61,5 l 10,1 -6,22 M 79,6 l 9,6 -9,11', 514, 211, '#394044')}
      <rect x="554" y="213" width="83" height="12" fill="#aaa69d"/>
    </g>`;
  return `
    <rect x="45" y="30" width="810" height="1030" rx="2" fill="${form.paper || '#faf9f3'}"/>
    <rect x="45" y="30" width="810" height="1030" rx="2" fill="none" stroke="#adb1af"/>
    <g fill="${form.fax ? '#535650' : '#223340'}">
      ${text(77, 77, 'PAPER HARBOR TRAINING FREIGHT', 19, 700)}
      ${text(77, 131, form.title, 43, 700)}
      ${text(77, 158, form.driver ? 'Carrier pickup copy' : 'Delivery record', 21)}
      ${line(77, 178, 820, 178, '#364856')}
      ${text(77, 209, 'DOCUMENT NUMBER', 16, 700)}
      ${text(77, 237, form.formNo, 27, 700)}
      ${text(511, 209, 'SHIPMENT ID', 16, 700)}
      ${number}
      ${line(77, 260, 820, 260)}
      ${text(77, 293, 'SHIP FROM', 16, 700)}
      ${text(77, 324, form.origin, 23)}
      ${text(511, 293, 'DELIVER TO', 16, 700)}
      ${text(511, 324, form.destination, 23)}
      ${line(77, 353, 820, 353)}
      ${text(77, 386, 'DATE', 16, 700)}
      ${text(77, 416, form.date, 22)}
      ${text(324, 386, 'LOCAL TIME', 16, 700)}
      ${text(324, 416, form.time, 22)}
      ${text(511, 386, 'SEAL / CHECK TAG', 16, 700)}
      ${text(511, 416, form.seal, 22)}
      <rect x="77" y="453" width="743" height="39" fill="#e2e7e6"/>
      ${text(92, 479, 'DESCRIPTION OF GOODS', 17, 700)}
      ${text(620, 479, 'PIECES', 17, 700)}
      ${line(602, 453, 602, 553)}
      ${text(92, 530, form.goods, 23)}
      ${text(620, 530, form.units, 23)}
      ${line(77, 553, 820, 553)}
      ${text(77, 589, 'REMARKS', 16, 700)}
      ${text(77, 623, form.result, 23)}
      ${line(77, 650, 820, 650, '#364856')}
      ${text(77, 687, 'ACKNOWLEDGEMENT', 18, 700)}
      ${text(77, 720, 'Recipient printed name', 17)}
      ${text(330, 720, form.print, 21)}
      ${line(311, 730, 545, 730)}
      ${text(77, 775, 'Recipient signature', 18, 700)}
      ${line(77, 842, 545, 842)}
      ${mark}
      ${form.stamp ? `<g transform="rotate(-8 677 783)" opacity=".66" stroke="#60596f"><rect x="602" y="749" width="185" height="64" rx="4" fill="none" stroke-width="2"/>${text(616, 775, 'DESK COPY', 17, 700)}${text(616, 796, 'RECEIVING', 14)}</g>` : ''}
      ${text(77, 907, 'Driver signature', 18, 700)}
      ${line(77, 973, 545, 973)}
      ${form.driver ? pen(pickupMark, 100, 915, '#293e61', 1.13) : ''}
      ${text(77, 1024, 'FICTIONAL TRAINING SPECIMEN  /  NOT FOR TRANSPORT', 14, 700)}
    </g>`;
}

function rasterMarkup(form) {
  const back = form.phone ? 'url(#desk)' : '#e5e7e5';
  const [transform, effects] = form.phone
    ? ['rotate(-3.2 450 550) translate(19 21) scale(.955)', 'filter="url(#soft)"']
    : form.fax ? ['', 'filter="url(#fax)"'] : ['', ''];
  return `<svg xmlns="http://www.w3.org/2000/svg" width="${WIDTH}" height="${HEIGHT}" viewBox="0 0 ${WIDTH} ${HEIGHT}">
    <defs>
      <linearGradient id="desk" x1="0" x2="1" y1="0" y2="1"><stop stop-color="#556466"/>
        <stop offset="1" stop-color="#aea69b"/></linearGradient>
      <linearGradient id="shade" x1="0" x2="1" y1="0" y2="1"><stop stop-color="#f8e8bd" stop-opacity=".03"/>
        <stop offset=".76" stop-color="#42483a" stop-opacity=".18"/><stop offset="1" stop-color="#1c2e25" stop-opacity=".26"/></linearGradient>
      <filter id="soft"><feGaussianBlur stdDeviation=".58"/></filter>
      <filter id="smear"><feGaussianBlur stdDeviation="4.5 1.5"/></filter>
      <filter id="fax"><feGaussianBlur stdDeviation=".72 .52"/></filter>
      <filter id="noise"><feTurbulence type="fractalNoise" baseFrequency=".78" numOctaves="2" seed="27"/></filter>
      <clipPath id="paper"><rect x="45" y="30" width="810" height="1030"/></clipPath>
    </defs>
    <rect width="${WIDTH}" height="${HEIGHT}" fill="${back}"/>
    <g transform="${transform}" ${effects} font-family="Arial, sans-serif">
      ${form.phone ? '<rect x="55" y="48" width="812" height="1030" rx="5" opacity=".24"/>' : ''}
      ${formMarkup(form)}
      ${form.fax ? `
        <rect x="75" y="799" width="472" height="18" fill="#d4d0c6" opacity=".60"/>
        <path d="M 101,809 L 177,813 L 211,818 L 198,823 L 109,819 Z" fill="#f4f2e8" opacity=".63"/>
        <path d="M 76,805 C 143,803 234,810 374,803 L 540,807" fill="none" stroke="#7e8078" stroke-width="2" opacity=".23"/>
        <rect x="45" y="30" width="810" height="1030" clip-path="url(#paper)" filter="url(#noise)" opacity=".21"/>` : ''}
      ${form.phone ? '<rect x="45" y="30" width="810" height="1030" fill="url(#shade)" opacity=".82"/>' : ''}
    </g></svg>`;
}

async function main() {
  if (process.argv.length !== 3) throw new Error('Usage: node generate.cjs <new output directory>');
  const out = resolve(process.argv[2]);
  await mkdir(out);
  const browser = await chromium.launch({ headless: true });
  try {
    const page = await browser.newPage({ viewport: { width: WIDTH, height: HEIGHT }, deviceScaleFactor: 1 });
    // The generator only needs its inline authored SVG, never network resources.
    await page.route('**/*', route => route.abort());
    for (const form of forms) {
      await page.setContent(`<html><head><style>html,body{margin:0}svg{display:block}</style></head><body>${rasterMarkup(form)}</body></html>`);
      await page.evaluate(() => document.fonts.ready);
      await page.screenshot({ path: join(out, form.file), ...(form.phone ? { quality: 82 } : {}) });
    }
  } finally {
    await browser.close();
  }
}

main().catch(error => { console.error(error.message); process.exitCode = 1; });
