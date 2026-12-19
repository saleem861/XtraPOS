// «أيقونة بطاقة العضوية» (19 ديسمبر 2026): المالك يختار صورة (شعار المحل)، فتُصغَّر هنا إلى PNG مربع بمقاسين
// (192 و512) على خلفية بيضاء، وهما ما يظهر أيقونةً على الشاشة الرئيسية لهاتف الزبون.
// المطابق في الخادم: MembershipCardIcon (يرفض ما ليس PNG مربعاً بالمقاس أو ما يزيد على 500 ك.ب).
export const cardIconMaxBytes = 500_000;

/** موضع الصورة داخل مربع الأيقونة: كاملة في الوسط بهامش صغير، دون قص. */
export function iconPlacement(width: number, height: number, size: number) {
  const room = size * 0.92;
  const scale = Math.min(room / Math.max(width, 1), room / Math.max(height, 1));
  const drawWidth = Math.round(width * scale);
  const drawHeight = Math.round(height * scale);
  return { x: Math.round((size - drawWidth) / 2), y: Math.round((size - drawHeight) / 2), width: drawWidth, height: drawHeight };
}

function load(file: File) {
  return new Promise<HTMLImageElement>((resolve, reject) => {
    const url = URL.createObjectURL(file);
    const image = new Image();
    image.onload = () => { URL.revokeObjectURL(url); resolve(image); };
    image.onerror = () => { URL.revokeObjectURL(url); reject(new Error("image")); };
    image.src = url;
  });
}

function draw(image: HTMLImageElement, size: number) {
  const canvas = document.createElement("canvas");
  canvas.width = size;
  canvas.height = size;
  const context = canvas.getContext("2d");
  if (!context) throw new Error("canvas");
  context.fillStyle = "#ffffff";
  context.fillRect(0, 0, size, size);
  context.imageSmoothingQuality = "high";
  const place = iconPlacement(image.naturalWidth, image.naturalHeight, size);
  context.drawImage(image, place.x, place.y, place.width, place.height);
  return canvas.toDataURL("image/png").split(",")[1] ?? "";
}

/** الصورتان بترميز base64 كما يطلبهما الخادم. يرمي رسالة عربية إن لم تصلح الصورة. */
export async function cardIconPngs(file: File) {
  if (!file.type.startsWith("image/")) throw new Error("اختر ملف صورة (PNG أو JPG).");
  let image: HTMLImageElement;
  try {
    image = await load(file);
  } catch {
    throw new Error("تعذر فتح الصورة. اختر صورة أخرى.");
  }
  if (image.naturalWidth < 64 || image.naturalHeight < 64) throw new Error("الصورة صغيرة جداً. اختر صورة بعرض 192 نقطة على الأقل.");
  const png192 = draw(image, 192);
  const png512 = draw(image, 512);
  // base64 أكبر من الملف بالثلث.
  if (!png192 || !png512 || png512.length * 0.75 > cardIconMaxBytes) throw new Error("الصورة كثيرة التفاصيل. اختر شعاراً أبسط (ألوان قليلة) أو صورة أصغر.");
  return { png192, png512 };
}
