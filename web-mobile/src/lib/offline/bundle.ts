import type JSZip from 'jszip';

/** 换包前先核对目录，避免部分传输的包覆盖可用的离线书。只读 ZIP 索引，不解压图片。 */
export function checkBundle(zip: JSZip, manifest: {
  kind: string;
  file: string;
  total?: number;
  num_pages?: number;
  chapters?: unknown[];
}): number {
  const comic = manifest.kind === 'comic';
  if ((!comic && manifest.kind !== 'txt' && manifest.kind !== 'epub') || !manifest.file) {
    throw new Error('无法识别离线包的类型或文件名');
  }
  const total = manifest.total || (comic ? manifest.num_pages : manifest.chapters?.length) || 0;
  if (!Number.isSafeInteger(total) || total <= 0) throw new Error('离线包缺少有效的章节或页数');
  for (let n = 1; n <= total; n++) {
    const path = comic
      ? `pages/${String(n).padStart(4, '0')}.jpg`
      : `chapters/${String(n).padStart(5, '0')}.json`;
    if (!zip.file(path)) throw new Error(`离线包缺少第 ${n} ${comic ? '页' : '章'}，请重新打包`);
  }
  return total;
}
