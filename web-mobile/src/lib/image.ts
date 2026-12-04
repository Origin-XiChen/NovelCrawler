/**
 * 把用户选的背景图压成可塞进 localStorage 的 data URL:
 * 阅读背景不需要原图分辨率,长边压到 1600px、JPEG 0.82 通常只有几百 KB。
 */
const MAX_SIDE = 1600;
const QUALITY = 0.82;

function loadImage(src: string): Promise<HTMLImageElement> {
  return new Promise((resolve, reject) => {
    const image = new Image();
    image.onload = () => resolve(image);
    image.onerror = () => reject(new Error('这张图片无法读取,换一张试试'));
    image.src = src;
  });
}

export async function compressBackground(file: File): Promise<string> {
  const url = URL.createObjectURL(file);
  try {
    const image = await loadImage(url);
    const width = image.naturalWidth || image.width;
    const height = image.naturalHeight || image.height;
    if (!width || !height) throw new Error('这张图片无法读取,换一张试试');
    const scale = Math.min(1, MAX_SIDE / Math.max(width, height));
    const canvas = document.createElement('canvas');
    canvas.width = Math.max(1, Math.round(width * scale));
    canvas.height = Math.max(1, Math.round(height * scale));
    const context = canvas.getContext('2d');
    if (!context) throw new Error('当前浏览器无法处理图片');
    context.drawImage(image, 0, 0, canvas.width, canvas.height);
    const data = canvas.toDataURL('image/jpeg', QUALITY);
    if (!data.startsWith('data:image/')) throw new Error('图片转换失败,换一张试试');
    return data;
  } finally {
    URL.revokeObjectURL(url);
  }
}
