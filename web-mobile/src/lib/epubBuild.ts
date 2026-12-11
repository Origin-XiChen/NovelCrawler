/**
 * 手机端本地生成 EPUB（jszip），供「直接抓取文库」后导入书架。
 *
 * 产出标准 EPUB 3 + NCX 兼容结构：mimetype 必须第一个且不压缩，
 * 章节一章一个 XHTML，按卷生成嵌套目录。
 */
import JSZip from 'jszip';

export interface EpubSection {
  title: string;
  volume: string;
  paragraphs: string[];
}

export interface EpubOptions {
  title: string;
  author?: string;
  cover?: Uint8Array;
  coverType?: string;
  sections: EpubSection[];
}

function escapeXml(value: string): string {
  return value
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&apos;');
}

function safeFileBase(title: string): string {
  return (title || 'book').replace(/[\\/:*?"<>|]/g, '_').trim().slice(0, 60) || 'book';
}

function chapterHref(index: number): string {
  return `text/chapter-${String(index + 1).padStart(3, '0')}.xhtml`;
}

function buildChapter(section: EpubSection): string {
  const body = section.paragraphs
    .filter((text) => text.trim().length > 0)
    .map((text) => `<p>${escapeXml(text)}</p>`)
    .join('\n');
  return `<?xml version="1.0" encoding="utf-8"?>
<!DOCTYPE html>
<html xmlns="http://www.w3.org/1999/xhtml" xml:lang="zh-CN" lang="zh-CN">
<head>
<meta charset="utf-8"/>
<title>${escapeXml(section.title)}</title>
<link rel="stylesheet" type="text/css" href="../style.css"/>
</head>
<body>
<h2 class="chapter-title">${escapeXml(section.title)}</h2>
${body || '<p class="empty">（本章正文抓取失败，可在电脑端补全）</p>'}
</body>
</html>`;
}

/** 按卷生成嵌套 NCX navMap。 */
function buildNcx(title: string, uid: string, sections: EpubSection[]): string {
  let order = 0;
  let html = '';
  let currentVolume = '';
  let volumeOpen = false;
  let volumeCount = 0;

  const closeVolume = () => {
    if (volumeOpen) html += '</navPoint>\n';
    volumeOpen = false;
  };

  sections.forEach((section, index) => {
    const volume = section.volume || '';
    if (volume && volume !== currentVolume) {
      closeVolume();
      currentVolume = volume;
      volumeCount += 1;
      order += 1;
      html += `<navPoint id="vol-${volumeCount}" playOrder="${order}"><navLabel><text>${escapeXml(
        volume,
      )}</text></navLabel><content src="${chapterHref(index)}"/>\n`;
      volumeOpen = true;
    }
    order += 1;
    html += `<navPoint id="ch-${index + 1}" playOrder="${order}"><navLabel><text>${escapeXml(
      section.title,
    )}</text></navLabel><content src="${chapterHref(index)}"/></navPoint>\n`;
  });
  closeVolume();

  return `<?xml version="1.0" encoding="utf-8"?>
<ncx xmlns="http://www.daisy.org/z3986/2005/ncx/" version="2005-1" xml:lang="zh-CN">
<head>
<meta name="dtb:uid" content="${escapeXml(uid)}"/>
<meta name="dtb:depth" content="2"/>
<meta name="dtb:totalPageCount" content="0"/>
<meta name="dtb:maxPageNumber" content="0"/>
</head>
<docTitle><text>${escapeXml(title)}</text></docTitle>
<navMap>
${html}</navMap>
</ncx>`;
}

function buildNav(sections: EpubSection[]): string {
  const items = sections
    .map(
      (section, index) =>
        `<li><a href="${chapterHref(index)}">${escapeXml(section.title)}</a></li>`,
    )
    .join('\n');
  return `<?xml version="1.0" encoding="utf-8"?>
<!DOCTYPE html>
<html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops" xml:lang="zh-CN">
<head><meta charset="utf-8"/><title>目录</title></head>
<body>
<nav epub:type="toc" id="toc"><h1>目录</h1><ol>
${items}
</ol></nav>
</body>
</html>`;
}

export async function buildEpub(options: EpubOptions): Promise<File> {
  const title = options.title.trim() || '未命名';
  const author = (options.author || '').trim();
  const uid = `urn:uuid:${crypto.randomUUID()}`;
  const modified = new Date().toISOString().replace(/\.\d+Z$/, 'Z');
  const hasCover = Boolean(options.cover && options.cover.length > 0);
  const coverName = hasCover
    ? options.coverType === 'image/png'
      ? 'cover.png'
      : 'cover.jpg'
    : '';

  const manifestItems = [
    '<item id="nav" href="nav.xhtml" media-type="application/xhtml+xml" properties="nav"/>',
    '<item id="ncx" href="toc.ncx" media-type="application/x-dtbncx+xml"/>',
    '<item id="css" href="style.css" media-type="text/css"/>',
    ...options.sections.map(
      (_, index) =>
        `<item id="ch${index + 1}" href="${chapterHref(index)}" media-type="application/xhtml+xml"/>`,
    ),
  ];
  if (hasCover) {
    manifestItems.push(
      `<item id="cover-image" href="${coverName}" media-type="${
        options.coverType || 'image/jpeg'
      }" properties="cover-image"/>`,
    );
  }
  const spineItems = options.sections
    .map((_, index) => `<itemref idref="ch${index + 1}"/>`)
    .join('\n');

  const opf = `<?xml version="1.0" encoding="utf-8"?>
<package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="bookid" xml:lang="zh-CN">
<metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
<dc:identifier id="bookid">${escapeXml(uid)}</dc:identifier>
<dc:title>${escapeXml(title)}</dc:title>
<dc:language>zh-CN</dc:language>
${author ? `<dc:creator>${escapeXml(author)}</dc:creator>` : ''}
<meta property="dcterms:modified">${modified}</meta>
${hasCover ? '<meta name="cover" content="cover-image"/>' : ''}
</metadata>
<manifest>
${manifestItems.join('\n')}
</manifest>
<spine toc="ncx">
${spineItems}
</spine>
</package>`;

  const container = `<?xml version="1.0" encoding="utf-8"?>
<container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
<rootfiles><rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/></rootfiles>
</container>`;

  const css = `body{font-family:serif;line-height:1.8;margin:1em;}
h2.chapter-title{font-size:1.2em;margin:0.6em 0 1em;}
p{text-indent:2em;margin:0.5em 0;}
p.empty{color:#888;text-indent:0;}`;

  const zip = new JSZip();
  zip.file('mimetype', 'application/epub+zip', { compression: 'STORE' });
  zip.file('META-INF/container.xml', container);
  zip.file('OEBPS/content.opf', opf);
  zip.file('OEBPS/toc.ncx', buildNcx(title, uid, options.sections));
  zip.file('OEBPS/nav.xhtml', buildNav(options.sections));
  zip.file('OEBPS/style.css', css);
  options.sections.forEach((section, index) => {
    zip.file(`OEBPS/${chapterHref(index)}`, buildChapter(section));
  });
  if (hasCover) {
    zip.file(`OEBPS/${coverName}`, options.cover as Uint8Array, { binary: true });
  }

  const blob = await zip.generateAsync({
    type: 'blob',
    mimeType: 'application/epub+zip',
    compression: 'DEFLATE',
    compressionOptions: { level: 6 },
  });
  return new File([blob], `${safeFileBase(title)}.epub`, { type: 'application/epub+zip' });
}
