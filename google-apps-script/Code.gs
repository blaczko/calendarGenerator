/**
 * Google Apps Script JSON API backend (Drive + Sheets).
 * Frontend lives on Cloudflare Pages: https://naptar-web.pages.dev/
 * Requires Config.gs. Redeploy after updating this file.
 *
 * doPost JSON: { "action": "createOrder", "args": [ ... ] }
 * doGet:
 *   ?api=ping              – health check
 *   ?page=previewServe     – preview strip (HTML img)
 *   ?page=shareImage       – optional OG image blob
 *   anything else          – redirect to Cloudflare frontend
 */

var MONTH_FOLDERS = [
  '01_Januar', '02_Februar', '03_Marcius', '04_Aprilis', '05_Majus', '06_Junius',
  '07_Julius', '08_Augusztus', '09_Szeptember', '10_Oktober', '11_November', '12_December'
];
var MAX_PHOTOS_PER_MONTH_DEFAULT = 6;
var MAX_PHOTOS_PER_MONTH_A5 = 2;
var PREVIEW_FILE_NAME = 'preview_strip.jpg';
/** @deprecated use maxPhotosForPaper_ */
var MAX_PHOTOS_PER_MONTH = MAX_PHOTOS_PER_MONTH_DEFAULT;
/** Public Cloudflare Pages origin (UI). Old /exec HTML routes redirect here. */
var FRONTEND_ORIGIN = 'https://naptar-web.pages.dev';
/** GitHub Pages share landing (Facebook OG / in-app browser handoff). */
var SHARE_LANDING_URL = 'https://blaczko.github.io/calendarGenerator/share/';

function cfg_() {
  return getAppConfig();
}

/** Tracking/noise query keys that must not affect routing or app state. */
var IGNORED_QUERY_KEYS_ = {
  fbclid: true,
  gclid: true,
  dclid: true,
  msclkid: true,
  twclid: true,
  mc_cid: true,
  mc_eid: true
};

function isIgnoredQueryKey_(key) {
  var k = String(key || '').toLowerCase();
  if (IGNORED_QUERY_KEYS_[k]) return true;
  if (k.indexOf('utm_') === 0) return true;
  return false;
}

/** Return request params without Facebook/ads tracking noise (fbclid, utm_*, …). */
function cleanRequestParams_(e) {
  var raw = (e && e.parameter) || {};
  var out = {};
  for (var key in raw) {
    if (!Object.prototype.hasOwnProperty.call(raw, key)) continue;
    if (isIgnoredQueryKey_(key)) continue;
    out[key] = raw[key];
  }
  return out;
}

/**
 * JSON API for external frontends (Cloudflare Pages → Worker/Pages Function → here).
 * Body: { "action": "createOrder", "args": [ payload ] }
 * Response: { "ok": true, "result": ... } or { "ok": false, "error": "..." }
 */
function doPost(e) {
  return apiJsonRespond_(function () {
    if (!e || !e.postData || !e.postData.contents) {
      throw new Error('Hiányzó kérés törzs.');
    }
    var body = JSON.parse(e.postData.contents);
    var action = String((body && body.action) || '');
    var args = (body && body.args) || [];
    if (!Array.isArray(args)) args = [args];
    return dispatchExternalApi_(action, args);
  });
}

function apiJsonRespond_(fn) {
  try {
    var result = fn();
    return ContentService
      .createTextOutput(JSON.stringify({ ok: true, result: result }))
      .setMimeType(ContentService.MimeType.JSON);
  } catch (err) {
    return ContentService
      .createTextOutput(JSON.stringify({
        ok: false,
        error: String((err && err.message) || err || 'Ismeretlen hiba')
      }))
      .setMimeType(ContentService.MimeType.JSON);
  }
}

function dispatchExternalApi_(action, args) {
  switch (action) {
    case 'getPublicConfig':
      return getPublicConfig();
    case 'createOrder':
      return createOrder(args[0]);
    case 'submitOrder':
      return submitOrder(args[0]);
    case 'getOrderByToken':
      return getOrderByToken(args[0]);
    case 'getOrderReviewByToken':
      return getOrderReviewByToken(args[0]);
    case 'getOrderReviewByOrderId':
      return getOrderReviewByOrderId(args[0]);
    case 'updateOrder':
      return updateOrder(args[0], args[1]);
    case 'updateOrderByOrderId':
      return updateOrderByOrderId(args[0], args[1]);
    case 'finalizeOrder':
      return finalizeOrder(args[0], args[1]);
    case 'uploadPhoto':
      return uploadPhoto(args[0], args[1], args[2]);
    case 'uploadPhotosBatch':
      return uploadPhotosBatch(args[0], args[1], args[2]);
    case 'uploadPhotosBatchByOrderId':
      return uploadPhotosBatchByOrderId(args[0], args[1], args[2]);
    case 'deletePhoto':
      return deletePhoto(args[0], args[1]);
    case 'deletePhotoByOrderId':
      return deletePhotoByOrderId(args[0], args[1]);
    case 'adminLogin':
      return adminLogin(args[0]);
    case 'adminListOrders':
      return adminListOrders(args[0], args[1]);
    case 'adminSetStatus':
      return adminSetStatus(args[0], args[1], args[2]);
    case 'markClientReview':
      return markClientReview(args[0]);
    case 'setOrderStatus':
      return setOrderStatus(args[0], args[1]);
    case 'getPreviewImageByOrderId':
      return getPreviewImageByOrderId(args[0]);
    case 'getPreviewImageByToken':
      return getPreviewImageByToken(args[0]);
    default:
      throw new Error('Ismeretlen művelet: ' + action);
  }
}

function doGet(e) {
  var params = cleanRequestParams_(e);
  var page = params.page || '';
  // Reuse cleaned params for downstream helpers that read e.parameter.
  e = e || {};
  e.parameter = params;

  // Lightweight JSON ping for the Cloudflare proxy health check.
  if (params.api === 'ping') {
    return apiJsonRespond_(function () {
      return { ok: true, service: 'naptar-api', ts: new Date().toISOString() };
    });
  }

  // Serve preview image as HTML (Drive hotlinks often break in browsers).
  if (page === 'previewServe') {
    return servePreviewStrip_(e);
  }

  // Open Graph / social crawlers need a raw image URL (not an HTML page).
  if (page === 'shareImage') {
    return serveShareImage_();
  }

  // Old share / UI routes → public frontends (no HtmlService templates left).
  if (page === 'share') {
    return htmlRedirect_(SHARE_LANDING_URL);
  }

  return htmlRedirect_(buildFrontendUrl_(params, e));
}

function buildFrontendUrl_(params, e) {
  var q = [];
  var page = params.page || 'customer';
  if (page === 'admin') page = 'customer'; // admin HTML removed; use API later
  q.push('page=' + encodeURIComponent(page));
  if (params.orderId) q.push('orderId=' + encodeURIComponent(params.orderId));
  if (params.token) q.push('token=' + encodeURIComponent(params.token));
  if (isOfficeParam_(e)) q.push('officeorder=true');
  return FRONTEND_ORIGIN + '/?' + q.join('&');
}

function htmlRedirect_(url) {
  var safe = String(url || FRONTEND_ORIGIN);
  var escaped = escapeHtml_(safe);
  var js = JSON.stringify(safe);
  return HtmlService.createHtmlOutput(
    '<!DOCTYPE html><html><head><meta charset="utf-8" />' +
    '<meta http-equiv="refresh" content="0;url=' + escaped + '" />' +
    '<script>location.replace(' + js + ');</script>' +
    '</head><body style="font-family:sans-serif;padding:24px">' +
    '<p>Átirányítás… <a href="' + escaped + '">Kattintson ide</a>.</p>' +
    '</body></html>'
  ).setTitle('Átirányítás');
}

function ensurePublicShareImage_(file) {
  if (!file) return null;
  try {
    file.setSharing(DriveApp.Access.ANYONE_WITH_LINK, DriveApp.Permission.VIEW);
  } catch (e) {
    // Owner may already have organization-only sharing policies.
  }
  return file;
}

function resolveShareImageFile_() {
  var config = cfg_();
  if (config.SHARE_IMAGE_FILE_ID) {
    try {
      return ensurePublicShareImage_(DriveApp.getFileById(config.SHARE_IMAGE_FILE_ID));
    } catch (e) {}
  }

  try {
    var root = getOrCreateRootFolder_();
    var names = ['share-preview.jpg', 'share-preview.jpeg', 'share-preview.png', 'og-image.jpg'];
    for (var i = 0; i < names.length; i++) {
      var it = root.getFilesByName(names[i]);
      if (it.hasNext()) return ensurePublicShareImage_(it.next());
    }
  } catch (e2) {}
  return null;
}

/**
 * Prefer a stable public HTTPS image URL (GitHub Pages / CDN).
 * Never use drive.google.com / lh3 links here — Facebook may open them when
 * the scrape fails, and they show "file cannot be opened" for visitors.
 */
function resolveShareImagePublicUrl_(webAppUrl) {
  var config = cfg_();
  if (config.SHARE_IMAGE_PUBLIC_URL) {
    return String(config.SHARE_IMAGE_PUBLIC_URL).trim();
  }
  // Optional: still allow serving the Drive file through Apps Script (not Drive UI).
  if (webAppUrl && resolveShareImageFile_()) {
    return webAppUrl + (webAppUrl.indexOf('?') >= 0 ? '&' : '?') + 'page=shareImage';
  }
  if (webAppUrl) {
    return webAppUrl + (webAppUrl.indexOf('?') >= 0 ? '&' : '?') + 'page=shareImage';
  }
  return '';
}

function serveShareImage_() {
  var file = resolveShareImageFile_();
  if (!file) {
    return HtmlService.createHtmlOutput(
      '<!DOCTYPE html><html><head><meta charset="utf-8" /><title>Hiányzó megosztási kép</title></head><body style="font-family:sans-serif;padding:24px">' +
      '<h1>Hiányzik a megosztási kép</h1>' +
      '<p>Töltse fel a <strong>share-preview.jpg</strong> fájlt a Naptar Drive gyökérmappába ' +
      '(ajánlott méret kb. 1200×630), vagy állítsa be a <code>SHARE_IMAGE_FILE_ID</code> értéket a Config.gs-ben.</p>' +
      '</body></html>'
    ).setTitle('Hiányzó megosztási kép');
  }
  // doGet cannot return a raw Blob — must be HtmlOutput / TextOutput.
  return htmlImageOutput_(file, 'Megosztási kép');
}

function escapeHtml_(s) {
  return String(s == null ? '' : s)
    .replace(/&/g, '&amp;')
    .replace(/"/g, '&quot;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;');
}

function getPublicConfig() {
  return {
    supportedYears: [2026, 2027, 2028, 2029],
    maxPhotosPerMonth: MAX_PHOTOS_PER_MONTH_DEFAULT,
    maxPhotosByPaperSize: {
      A4: MAX_PHOTOS_PER_MONTH_DEFAULT,
      A3: MAX_PHOTOS_PER_MONTH_DEFAULT,
      A5: MAX_PHOTOS_PER_MONTH_A5
    },
    pricesRon: {
      A4: 60,
      A3: null,
      A5: null
    },
    calendarFormats: [
      { value: 'portrait', labelHu: 'Álló (portrait)' },
      { value: 'landscape', labelHu: 'Fekvő (landscape)' }
    ],
    paperSizes: [
      { value: 'A4', labelHu: 'A4' },
      { value: 'A3', labelHu: 'A3' },
      { value: 'A5', labelHu: 'A5 asztali' }
    ],
    printFinishes: [
      { value: 'fenyes', labelHu: 'Fényes' },
      { value: 'matt', labelHu: 'Matt' }
    ],
    months: [
      'Január', 'Február', 'Március', 'Április', 'Május', 'Június',
      'Július', 'Augusztus', 'Szeptember', 'Október', 'November', 'December'
    ]
  };
}

/**
 * Create order early as a LEAD when name + phone are known (background save).
 * privacyConsent may be false for draft; finalizeOrder requires true and promotes LEAD → NEW.
 */
function createOrder(payload) {
  if (!payload || !payload.fullName || !payload.phone) {
    throw new Error('Hiányzó kötelező mezők (név, telefon).');
  }
  if (!isRomanianPhone_(payload.phone)) {
    throw new Error('Csak román telefonszám fogadható el (pl. +40 712 345 678 vagy 0712 345 678).');
  }

  var calendarYear = Number(payload.calendarYear) || (new Date().getFullYear() + 1);
  var year = String(calendarYear);
  var root = getOrCreateRootFolder_();
  var yearFolder = getOrCreateChild_(root, year);
  var orderId = nextOrderId_(year);
  var safeName = String(payload.fullName).replace(/[^\w\- ]+/g, '').replace(/\s+/g, '_');
  var orderFolder = yearFolder.createFolder(orderId + '_' + safeName);

  for (var i = 0; i < MONTH_FOLDERS.length; i++) {
    orderFolder.createFolder(MONTH_FOLDERS[i]);
  }
  var meta = orderFolder.createFolder('00_Megrendelo_adatai');

  var editToken = Utilities.getUuid().replace(/-/g, '') + Utilities.getUuid().replace(/-/g, '');
  var tokenHash = hashToken_(editToken);
  var now = new Date().toISOString();
  var status = String(payload.status || 'LEAD').toUpperCase() === 'NEW' ? 'NEW' : 'LEAD';
  var record = {
    orderId: orderId,
    fullName: payload.fullName,
    phone: payload.phone,
    email: payload.email || '',
    calendarYear: calendarYear,
    calendarLanguage: payload.calendarLanguage || 'hu',
    calendarFormatPref: payload.calendarFormatPref || 'portrait',
    paperSize: normalizePaperSize_(payload.paperSize),
    printFinish: normalizePrintFinish_(payload.printFinish),
    quantity: normalizeQuantity_(payload.quantity),
    comments: payload.comments || '',
    events: sanitizeEvents_(payload.events || [], calendarYear),
    photos: [],
    status: status,
    privacyConsent: !!payload.privacyConsent,
    directFromOffice: !!payload.directFromOffice,
    createdAt: now,
    updatedAt: now,
    editTokenHash: tokenHash,
    driveFolderUrl: orderFolder.getUrl(),
    driveFolderId: orderFolder.getId()
  };

  writeRecord_(meta, record);
  PropertiesService.getScriptProperties().setProperty('tok_' + tokenHash, orderFolder.getId());
  appendSheetRow_(record);

  return {
    orderId: orderId,
    editToken: editToken,
    driveFolderUrl: orderFolder.getUrl(),
    order: publicOrder_(record)
  };
}

/** Backward-compatible alias used by older Customer.html */
function submitOrder(payload) {
  if (!payload.privacyConsent) {
    throw new Error('Adatkezelési hozzájárulás kötelező.');
  }
  return createOrder(payload);
}

function getOrderByToken(editToken) {
  var ctx = loadOrderCtx_(editToken);
  return { order: enrichOrder_(ctx) };
}

/**
 * Review payload by edit token (preferred after checkout).
 */
function getOrderReviewByToken(editToken) {
  var ctx = loadOrderCtx_(editToken);
  return buildReviewPayload_(ctx, editToken);
}

/**
 * Review payload by public order number (lookup page).
 */
function getOrderReviewByOrderId(orderId) {
  var ctx = loadOrderCtxByOrderId_(orderId);
  return buildReviewPayload_(ctx, '');
}

function updateOrder(editToken, payload) {
  return updateOrderResolved_(loadOrderCtx_(editToken), payload);
}

/** Update by order id while status is NEW (lookup/review without token). */
function updateOrderByOrderId(orderId, payload) {
  return updateOrderResolved_(loadOrderCtxByOrderId_(orderId), payload);
}

function updateOrderResolved_(ctx, payload) {
  assertEditable_(ctx.record);
  var record = ctx.record;
  if (payload.fullName != null) record.fullName = payload.fullName;
  if (payload.phone != null) {
    if (!isRomanianPhone_(payload.phone)) {
      throw new Error('Csak román telefonszám fogadható el.');
    }
    record.phone = payload.phone;
  }
  if (payload.email != null) record.email = payload.email;
  if (payload.calendarYear != null) record.calendarYear = Number(payload.calendarYear);
  if (payload.calendarFormatPref != null) record.calendarFormatPref = payload.calendarFormatPref;
  if (payload.paperSize != null) record.paperSize = normalizePaperSize_(payload.paperSize);
  if (payload.printFinish != null) record.printFinish = normalizePrintFinish_(payload.printFinish);
  if (payload.quantity != null) record.quantity = normalizeQuantity_(payload.quantity);
  if (payload.calendarLanguage != null) record.calendarLanguage = payload.calendarLanguage;
  if (payload.comments != null) record.comments = payload.comments;
  if (payload.events) {
    record.events = sanitizeEvents_(payload.events, record.calendarYear);
  }
  if (payload.privacyConsent === true) {
    record.privacyConsent = true;
    // Completed checkout: promote lead to a real NEW order.
    if (record.status === 'LEAD') record.status = 'NEW';
  }
  if (payload.status != null) {
    var nextStatus = String(payload.status || '').toUpperCase();
    if (nextStatus === 'LEAD' || nextStatus === 'NEW') record.status = nextStatus;
  }
  record.updatedAt = new Date().toISOString();
  writeRecord_(ctx.metaFolder, record);
  updateSheetRow_(record);
  return { order: enrichOrder_(ctx) };
}

function finalizeOrder(editToken, payload) {
  if (!payload || !payload.privacyConsent) {
    throw new Error('Adatkezelési hozzájárulás kötelező a véglegesítéshez.');
  }
  payload.privacyConsent = true;
  payload.status = 'NEW';
  return updateOrder(editToken, payload);
}

/**
 * Upload one photo. filePayload = { name, mimeType, dataBase64 }
 */
function uploadPhoto(editToken, month, filePayload) {
  return uploadPhotosBatch(editToken, month, [filePayload]);
}

/**
 * Upload many photos for one month in a single server round-trip.
 * filePayloads = [{ name, mimeType, dataBase64 }, ...]
 * Uses a script lock so parallel client uploads cannot corrupt megrendeles.json.
 */
function uploadPhotosBatch(editToken, month, filePayloads) {
  var ctx = loadOrderCtx_(editToken);
  var lock = LockService.getScriptLock();
  lock.waitLock(60000);
  try {
    uploadPhotosBatchUnlocked_(ctx, month, filePayloads);
  } finally {
    lock.releaseLock();
  }
  // Enrich (URL building) outside the lock — never block other uploads on Drive sharing.
  return { order: enrichOrder_(ctx) };
}

function uploadPhotosBatchByOrderId(orderId, month, filePayloads) {
  var ctx = loadOrderCtxByOrderId_(orderId);
  var lock = LockService.getScriptLock();
  lock.waitLock(60000);
  try {
    uploadPhotosBatchUnlocked_(ctx, month, filePayloads);
  } finally {
    lock.releaseLock();
  }
  return { order: enrichOrder_(ctx) };
}

function uploadPhotosBatchUnlocked_(ctx, month, filePayloads) {
  assertEditable_(ctx.record);
  month = Number(month);
  if (month < 1 || month > 12) throw new Error('Érvénytelen hónap.');
  if (!filePayloads || !filePayloads.length) throw new Error('Nincs feltöltött fájl.');

  var inMonth = 0;
  var i;
  for (i = 0; i < (ctx.record.photos || []).length; i++) {
    if (ctx.record.photos[i].month === month) inMonth++;
  }
  var maxPhotos = maxPhotosForPaper_(ctx.record.paperSize);
  var remaining = maxPhotos - inMonth;
  if (remaining <= 0) {
    throw new Error('Havonként maximum ' + maxPhotos + ' fénykép' +
      (normalizePaperSize_(ctx.record.paperSize) === 'A5' ? ' (A5 asztali).' : '.'));
  }

  var toSave = filePayloads.slice(0, remaining);
  var monthFolder = getChildFolder_(ctx.orderFolder, MONTH_FOLDERS[month - 1]);
  ctx.record.photos = ctx.record.photos || [];

  // Avoid double-submit orphans: same original name in this month → replace, don't add another file.
  var existingByName = {};
  for (i = 0; i < ctx.record.photos.length; i++) {
    var existing = ctx.record.photos[i];
    if (Number(existing.month) !== month) continue;
    var key = String(existing.originalFilename || '').toLowerCase();
    if (key) existingByName[key] = existing;
  }

  for (i = 0; i < toSave.length; i++) {
    var filePayload = toSave[i];
    if (!filePayload || !filePayload.dataBase64) continue;
    var mime = filePayload.mimeType || 'image/jpeg';
    if (mime !== 'image/jpeg' && mime !== 'image/png' && mime !== 'image/webp') {
      throw new Error('Csak JPG, PNG vagy WebP engedélyezett: ' + (filePayload.name || ''));
    }
    var bytes = Utilities.base64Decode(filePayload.dataBase64);
    if (bytes.length > 10 * 1024 * 1024) {
      throw new Error('A fájl túl nagy (max. 10 MB): ' + (filePayload.name || ''));
    }
    var safeName = String(filePayload.name || 'photo.jpg').replace(/[\\\/]+/g, '_');
    var nameKey = safeName.toLowerCase();
    var stored = Utilities.getUuid() + '_' + safeName;
    var blob = Utilities.newBlob(bytes, mime, stored);

    var prior = existingByName[nameKey];
    if (prior && prior.id) {
      try {
        DriveApp.getFileById(prior.id).setTrashed(true);
      } catch (trashErr) {}
      // Drop prior JSON entry — replaced below.
      ctx.record.photos = ctx.record.photos.filter(function (p) {
        return !(p && p.id === prior.id);
      });
      inMonth = Math.max(0, inMonth - 1);
    }

    // Also trash orphan Drive files with the same original suffix (failed prior retries).
    trashMonthFilesWithOriginalName_(monthFolder, safeName);

    var file = monthFolder.createFile(blob);
    try {
      file.setSharing(DriveApp.Access.ANYONE_WITH_LINK, DriveApp.Permission.VIEW);
    } catch (shareErr) {}
    var entry = {
      id: file.getId(),
      month: month,
      sortOrder: inMonth + i,
      originalFilename: safeName,
      mimeType: mime,
      sizeBytes: bytes.length
    };
    ctx.record.photos.push(entry);
    existingByName[nameKey] = entry;
  }

  ctx.record.updatedAt = new Date().toISOString();
  writeRecord_(ctx.metaFolder, ctx.record);
  updateSheetRow_(ctx.record);
}

/** Remove Drive orphans named "{uuid}_{original}" for a given original filename. */
function trashMonthFilesWithOriginalName_(monthFolder, originalFilename) {
  var suffix = '_' + String(originalFilename || '');
  if (suffix.length < 3) return;
  var it = monthFolder.getFiles();
  while (it.hasNext()) {
    var f = it.next();
    var n = f.getName() || '';
    if (n === originalFilename || n.slice(-suffix.length) === suffix) {
      try { f.setTrashed(true); } catch (e) {}
    }
  }
}

function deletePhoto(editToken, photoId) {
  var ctx = loadOrderCtx_(editToken);
  var lock = LockService.getScriptLock();
  lock.waitLock(60000);
  try {
    deletePhotoUnlocked_(ctx, photoId);
  } finally {
    lock.releaseLock();
  }
  return { order: enrichOrder_(ctx) };
}

function deletePhotoByOrderId(orderId, photoId) {
  var ctx = loadOrderCtxByOrderId_(orderId);
  var lock = LockService.getScriptLock();
  lock.waitLock(60000);
  try {
    deletePhotoUnlocked_(ctx, photoId);
  } finally {
    lock.releaseLock();
  }
  return { order: enrichOrder_(ctx) };
}

function deletePhotoUnlocked_(ctx, photoId) {
  assertEditable_(ctx.record);
  var photos = ctx.record.photos || [];
  var kept = [];
  var found = false;
  for (var i = 0; i < photos.length; i++) {
    if (photos[i].id === photoId) {
      found = true;
      try {
        DriveApp.getFileById(photoId).setTrashed(true);
      } catch (e) {}
    } else {
      kept.push(photos[i]);
    }
  }
  if (!found) throw new Error('Fénykép nem található.');
  ctx.record.photos = kept;
  ctx.record.updatedAt = new Date().toISOString();
  writeRecord_(ctx.metaFolder, ctx.record);
  updateSheetRow_(ctx.record);
}

function assertAdminPassword_(password) {
  var expected = cfg_().ADMIN_PASSWORD;
  if (!expected) throw new Error('Admin jelszó nincs beállítva a Config.gs fájlban.');
  if (password !== expected) throw new Error('Hibás admin jelszó.');
  return true;
}

/** Public admin API: check password (does not return the password). */
function adminLogin(password) {
  assertAdminPassword_(password);
  return {
    ok: true,
    spreadsheetName: cfg_().SPREADSHEET_NAME,
    rootFolderName: cfg_().ROOT_FOLDER_NAME,
    spreadsheetUrl: 'https://docs.google.com/spreadsheets/d/' + cfg_().SPREADSHEET_ID + '/edit',
    driveRootUrl: 'https://drive.google.com/drive/folders/' + cfg_().ROOT_FOLDER_ID
  };
}

/** List orders from the Orders spreadsheet. */
function adminListOrders(password, filters) {
  assertAdminPassword_(password);
  filters = filters || {};
  var sheet = openOrdersSheet_();
  var data = sheet.getDataRange().getValues();
  var orders = [];
  var counts = {
    LEAD: 0,
    NEW: 0,
    IN_PROGRESS: 0,
    CLIENT_REVIEW: 0,
    WAITING_FOR_CUSTOMER: 0,
    COMPLETED: 0,
    CANCELLED: 0,
    DEAD: 0,
    OTHER: 0
  };

  for (var r = 1; r < data.length; r++) {
    var row = data[r];
    if (!row[0]) continue;
    var officeRaw = String(row[11] || '').toUpperCase();
    var order = {
      orderId: String(row[0]),
      createdAt: String(row[1] || ''),
      fullName: String(row[2] || ''),
      phone: String(row[3] || ''),
      email: String(row[4] || ''),
      calendarYear: row[5],
      status: String(row[6] || 'NEW'),
      photoCount: Number(row[7] || 0),
      eventCount: Number(row[8] || 0),
      driveFolderUrl: String(row[9] || ''),
      updatedAt: String(row[10] || ''),
      directFromOffice: officeRaw === 'YES' || officeRaw === 'TRUE' || officeRaw === '1',
      quantity: normalizeQuantity_(row[15])
    };

    if (filters.search) {
      var q = String(filters.search).toLowerCase();
      var blob = (order.fullName + ' ' + order.phone + ' ' + order.orderId + ' ' + order.email).toLowerCase();
      if (blob.indexOf(q) === -1) continue;
    }
    if (filters.year && String(order.calendarYear) !== String(filters.year)) continue;
    if (filters.status && order.status !== filters.status) continue;

    if (counts[order.status] != null) counts[order.status]++;
    else counts.OTHER++;
    orders.push(order);
  }

  orders.sort(function (a, b) {
    return String(b.createdAt).localeCompare(String(a.createdAt));
  });

  return { orders: orders, total: orders.length, counts: counts };
}

/** Update order status in Sheets (+ megrendeles.json when Drive folder is known). */
function adminSetStatus(password, orderId, status) {
  assertAdminPassword_(password);
  var allowed = {
    LEAD: 1,
    NEW: 1,
    IN_PROGRESS: 1,
    CLIENT_REVIEW: 1,
    WAITING_FOR_CUSTOMER: 1,
    COMPLETED: 1,
    CANCELLED: 1,
    DEAD: 1
  };
  if (!allowed[status]) throw new Error('Érvénytelen státusz.');
  return setOrderStatusInternal_(orderId, status);
}

/**
 * Desktop export → customer review: lock web uploads/events and show design preview.
 * No admin password (only this one transition is allowed).
 */
function markClientReview(orderId) {
  return setOrderStatusInternal_(orderId, 'CLIENT_REVIEW');
}

/**
 * Desktop / automation: set any allowed order status (Sheet + Drive JSON).
 * Keeps spreadsheet, review page, and local megrendeles.json in sync.
 */
function setOrderStatus(orderId, status) {
  var next = String(status || '').toUpperCase().trim();
  var allowed = {
    LEAD: 1,
    NEW: 1,
    IN_PROGRESS: 1,
    CLIENT_REVIEW: 1,
    WAITING_FOR_CUSTOMER: 1,
    COMPLETED: 1,
    CANCELLED: 1,
    DEAD: 1
  };
  if (!allowed[next]) throw new Error('Érvénytelen státusz: ' + status);
  return setOrderStatusInternal_(orderId, next);
}

function setOrderStatusInternal_(orderId, status) {
  var sheet = openOrdersSheet_();
  var data = sheet.getDataRange().getValues();
  var found = false;
  var driveUrl = '';
  for (var r = 1; r < data.length; r++) {
    if (String(data[r][0]) === String(orderId)) {
      sheet.getRange(r + 1, 7).setValue(status);
      sheet.getRange(r + 1, 11).setValue(new Date().toISOString());
      driveUrl = String(data[r][9] || '');
      found = true;
      break;
    }
  }
  if (!found) throw new Error('Megrendelés nem található: ' + orderId);

  if (driveUrl) {
    try {
      var folderId = extractDriveFolderId_(driveUrl);
      if (folderId) {
        var orderFolder = DriveApp.getFolderById(folderId);
        var meta = getChildFolder_(orderFolder, '00_Megrendelo_adatai');
        var record = readRecord_(meta);
        record.status = status;
        record.updatedAt = new Date().toISOString();
        writeRecord_(meta, record);
      }
    } catch (e) {
      // Sheet update already succeeded; Drive JSON sync is best-effort.
    }
  }
  return { ok: true, orderId: orderId, status: status };
}

function extractDriveFolderId_(url) {
  var m = String(url).match(/\/folders\/([a-zA-Z0-9_-]+)/);
  return m ? m[1] : '';
}

function isRomanianPhone_(raw) {
  var cleaned = String(raw || '').replace(/[\s\-().]/g, '');
  return (
    /^\+40[237]\d{8}$/.test(cleaned) ||
    /^0040[237]\d{8}$/.test(cleaned) ||
    /^0[237]\d{8}$/.test(cleaned)
  );
}

function assertEventsInYear_(year, events) {
  for (var i = 0; i < (events || []).length; i++) {
    var d = events[i].eventDate;
    if (!d || !events[i].description) throw new Error('Az esemény dátuma és leírása kötelező.');
    if (String(d).slice(0, 4) !== String(year)) {
      throw new Error('Az esemény dátuma nem esik a ' + year + ' évre: ' + d);
    }
  }
}

/** Drop blank rows; keep only dated + described events in the calendar year. */
function sanitizeEvents_(events, year) {
  var out = [];
  for (var i = 0; i < (events || []).length; i++) {
    var raw = events[i] || {};
    var d = raw.eventDate || raw.EventDate || '';
    var desc = String(raw.description || raw.Description || '').trim();
    if (!d || !desc) continue;
    if (year && String(d).slice(0, 4) !== String(year)) {
      throw new Error('Az esemény dátuma nem esik a ' + year + ' évre: ' + d);
    }
    out.push({ eventDate: d, description: desc });
  }
  return out;
}

function isCustomerEditableStatus_(status) {
  var s = String(status || '').toUpperCase();
  return s === 'NEW' || s === 'LEAD';
}

function assertEditable_(record) {
  if (!record || !isCustomerEditableStatus_(record.status)) {
    throw new Error(
      'A megrendelés már nem szerkeszthető' +
        (record && record.status ? ' (státusz: ' + record.status + ')' : '') +
        '.'
    );
  }
}

function hashToken_(token) {
  return Utilities.base64EncodeWebSafe(
    Utilities.computeDigest(Utilities.DigestAlgorithm.SHA_256, token)
  );
}

function loadOrderCtx_(editToken) {
  if (!editToken) throw new Error('Hiányzó szerkesztő token.');
  var hash = hashToken_(editToken);
  var folderId = PropertiesService.getScriptProperties().getProperty('tok_' + hash);
  if (!folderId) throw new Error('Érvénytelen vagy lejárt szerkesztő link.');
  var orderFolder = DriveApp.getFolderById(folderId);
  var metaFolder = getChildFolder_(orderFolder, '00_Megrendelo_adatai');
  var record = readRecord_(metaFolder);
  return { orderFolder: orderFolder, metaFolder: metaFolder, record: record };
}

function loadOrderCtxByOrderId_(orderId) {
  if (!orderId) throw new Error('Hiányzó rendelésszám.');
  var sheet = openOrdersSheet_();
  var data = sheet.getDataRange().getValues();
  var driveUrl = '';
  for (var r = 1; r < data.length; r++) {
    if (String(data[r][0]) === String(orderId).trim()) {
      driveUrl = String(data[r][9] || '');
      break;
    }
  }
  if (!driveUrl) throw new Error('Megrendelés nem található: ' + orderId);
  var folderId = extractDriveFolderId_(driveUrl);
  if (!folderId) throw new Error('Drive mappa hiányzik a megrendeléshez.');
  var orderFolder = DriveApp.getFolderById(folderId);
  var metaFolder = getChildFolder_(orderFolder, '00_Megrendelo_adatai');
  var record = readRecord_(metaFolder);
  // Prefer live sheet status if JSON lags.
  try {
    for (var i = 1; i < data.length; i++) {
      if (String(data[i][0]) === String(orderId).trim()) {
        if (data[i][6]) record.status = String(data[i][6]);
        break;
      }
    }
  } catch (e) {}
  return { orderFolder: orderFolder, metaFolder: metaFolder, record: record };
}

function buildReviewPayload_(ctx, editToken) {
  var order = enrichOrder_(ctx);
  return {
    order: order,
    editable: isCustomerEditableStatus_(order.status),
    editToken: editToken || '',
    previewUrl: order.previewUrl || '',
    webAppUrl: (function () {
      try { return ScriptApp.getService().getUrl() || ''; } catch (e) { return ''; }
    })()
  };
}

function enrichOrder_(ctx) {
  var order = publicOrder_(ctx.record);
  order.photos = enrichPhotos_(ctx.record.photos || []);
  var isDead = String(order.status || '').toUpperCase() === 'DEAD';
  if (isDead) {
    return {
      orderId: order.orderId,
      status: 'DEAD',
      hasPreview: false,
      previewUrl: '',
      photos: [],
      events: [],
      editable: false,
      accessBlocked: true
    };
  }
  var previewFile = findPreviewFile_(ctx.orderFolder, ctx.metaFolder);
  order.hasPreview = !!previewFile;
  order.previewUrl = previewFile ? findPreviewUrl_(ctx.orderFolder, ctx.metaFolder) : '';
  order.editable = isCustomerEditableStatus_(order.status);
  return order;
}

function enrichPhotos_(photos) {
  var out = [];
  for (var i = 0; i < photos.length; i++) {
    var p = photos[i];
    var copy = {
      id: p.id,
      month: p.month,
      sortOrder: p.sortOrder,
      originalFilename: p.originalFilename,
      mimeType: p.mimeType,
      sizeBytes: p.sizeBytes,
      viewUrl: '',
      thumbUrl: ''
    };
    // URLs only — sharing is set once at upload time (setSharing here caused lock timeouts).
    if (p.id) {
      copy.viewUrl = 'https://drive.google.com/uc?export=view&id=' + p.id;
      copy.thumbUrl = 'https://drive.google.com/thumbnail?id=' + p.id + '&sz=w400';
    }
    out.push(copy);
  }
  return out;
}

function findPreviewFile_(orderFolder, metaFolder) {
  var file = findNamedFile_(metaFolder, PREVIEW_FILE_NAME);
  if (!file) file = findNamedFile_(orderFolder, PREVIEW_FILE_NAME);
  return file;
}

function findPreviewUrl_(orderFolder, metaFolder) {
  var file = findPreviewFile_(orderFolder, metaFolder);
  if (!file) return '';
  try {
    file.setSharing(DriveApp.Access.ANYONE_WITH_LINK, DriveApp.Permission.VIEW);
  } catch (e) {}
  // Prefer googleusercontent host — uc?export=view is frequently blocked.
  return 'https://lh3.googleusercontent.com/d/' + file.getId();
}

function findNamedFile_(folder, name) {
  try {
    var it = folder.getFilesByName(name);
    if (it.hasNext()) return it.next();
  } catch (e) {}
  return null;
}

/** Preview bytes for Cloudflare proxy (avoids Drive hotlinks /u/N/ iframe breakage). */
function getPreviewImageByOrderId(orderId) {
  return buildPreviewImagePayload_(loadOrderCtxByOrderId_(orderId));
}

function getPreviewImageByToken(editToken) {
  return buildPreviewImagePayload_(loadOrderCtx_(editToken));
}

function buildPreviewImagePayload_(ctx) {
  if (ctx && ctx.record && String(ctx.record.status || '').toUpperCase() === 'DEAD') {
    throw new Error('A rendelése már nem elérhető.');
  }
  var file = findPreviewFile_(ctx.orderFolder, ctx.metaFolder);
  if (!file) throw new Error('Az előnézet még nem készült el ehhez a rendeléshez.');
  var blob = file.getBlob();
  var mime = blob.getContentType() || 'image/jpeg';
  return {
    mimeType: mime,
    base64: Utilities.base64Encode(blob.getBytes()),
    filename: file.getName()
  };
}

/**
 * Serves the preview strip for the review page
 * (?page=previewServe&orderId=... / token=...).
 * Web apps cannot return a raw Blob from doGet — wrap as HtmlOutput.
 */
function servePreviewStrip_(e) {
  try {
    var token = (e && e.parameter && e.parameter.token) || '';
    var orderId = (e && e.parameter && e.parameter.orderId) || '';
    if (!token && !orderId) {
      return htmlMessageOutput_('Hiányzik a rendelésszám vagy a token.', 'Előnézet');
    }
    var ctx = token ? loadOrderCtx_(token) : loadOrderCtxByOrderId_(orderId);
    if (ctx && ctx.record && String(ctx.record.status || '').toUpperCase() === 'DEAD') {
      return htmlMessageOutput_('A rendelése már nem elérhető.', 'Előnézet');
    }
    var file = findPreviewFile_(ctx.orderFolder, ctx.metaFolder);
    if (!file) {
      return htmlMessageOutput_(
        'Az előnézet még nem készült el ehhez a rendeléshez.',
        'Előnézet'
      );
    }
    return htmlImageOutput_(file, 'Naptár előnézet');
  } catch (err) {
    return htmlMessageOutput_(
      (err && err.message) ? err.message : String(err),
      'Előnézet hiba'
    );
  }
}

/**
 * HtmlOutput page that displays a Drive image.
 * Prefer a public Drive URL (large previews blow HtmlService base64 limits).
 * Never return a raw Blob from doGet — that yields
 * "returned value is not a supported return type".
 */
function htmlImageOutput_(file, title) {
  try {
    file.setSharing(DriveApp.Access.ANYONE_WITH_LINK, DriveApp.Permission.VIEW);
  } catch (eShare) {}

  var id = file.getId();
  var primary = 'https://lh3.googleusercontent.com/d/' + id + '=w2400';
  var fallback = 'https://drive.google.com/thumbnail?id=' + id + '&sz=w2400';
  var html =
    '<!DOCTYPE html><html><head><meta charset="utf-8" />' +
    '<meta name="viewport" content="width=device-width, initial-scale=1" />' +
    '<title>' + escapeHtml_(title || 'Előnézet') + '</title>' +
    '<style>html,body{margin:0;background:#1a1510;min-height:100%}' +
    'img{display:block;width:100%;height:auto}</style></head><body>' +
    '<img alt="' + escapeHtml_(title || 'előnézet') + '" src="' + primary + '" ' +
    'onerror="this.onerror=null;this.src=\'' + fallback + '\'" />' +
    '</body></html>';
  return HtmlService.createHtmlOutput(html)
    .setTitle(title || 'Előnézet')
    .setXFrameOptionsMode(HtmlService.XFrameOptionsMode.ALLOWALL);
}

function htmlMessageOutput_(message, title) {
  var html =
    '<!DOCTYPE html><html><head><meta charset="utf-8" />' +
    '<meta name="viewport" content="width=device-width, initial-scale=1" />' +
    '<title>' + escapeHtml_(title || 'Üzenet') + '</title>' +
    '<style>body{margin:0;font-family:Georgia,serif;background:#f7f1e8;color:#2a241c;' +
    'padding:24px;line-height:1.45}</style></head><body><p>' +
    escapeHtml_(message) + '</p></body></html>';
  return HtmlService.createHtmlOutput(html)
    .setTitle(title || 'Üzenet')
    .setXFrameOptionsMode(HtmlService.XFrameOptionsMode.ALLOWALL);
}

function readRecord_(metaFolder) {
  var files = metaFolder.getFilesByName('megrendeles.json');
  if (!files.hasNext()) throw new Error('Megrendelés adatfájl hiányzik.');
  return JSON.parse(files.next().getBlob().getDataAsString());
}

function writeRecord_(metaFolder, record) {
  record.quantity = normalizeQuantity_(record.quantity);
  var content = JSON.stringify(record, null, 2);
  var files = metaFolder.getFilesByName('megrendeles.json');
  if (files.hasNext()) {
    files.next().setContent(content);
    return;
  }
  metaFolder.createFile('megrendeles.json', content, MimeType.PLAIN_TEXT);
}

function isOfficeParam_(e) {
  var p = (e && e.parameter) || {};
  var officeOrder = String(p.officeorder || '').toLowerCase();
  return officeOrder === 'true' || officeOrder === '1' || officeOrder === 'yes';
}

function publicOrder_(record) {
  return {
    orderId: record.orderId,
    fullName: record.fullName,
    phone: record.phone,
    email: record.email,
    calendarYear: record.calendarYear,
    calendarLanguage: record.calendarLanguage,
    calendarFormatPref: record.calendarFormatPref,
    paperSize: normalizePaperSize_(record.paperSize),
    printFinish: normalizePrintFinish_(record.printFinish),
    quantity: normalizeQuantity_(record.quantity),
    comments: record.comments,
    events: record.events || [],
    photos: record.photos || [],
    status: record.status,
    privacyConsent: record.privacyConsent,
    directFromOffice: !!record.directFromOffice,
    driveFolderUrl: record.driveFolderUrl,
    driveFolderId: record.driveFolderId || '',
    createdAt: record.createdAt,
    updatedAt: record.updatedAt
  };
}

function getOrCreateRootFolder_() {
  var config = cfg_();
  if (config.ROOT_FOLDER_ID) return DriveApp.getFolderById(config.ROOT_FOLDER_ID);
  var it = DriveApp.getFoldersByName(config.ROOT_FOLDER_NAME);
  return it.hasNext() ? it.next() : DriveApp.createFolder(config.ROOT_FOLDER_NAME);
}

function getOrCreateChild_(parent, name) {
  var it = parent.getFoldersByName(name);
  return it.hasNext() ? it.next() : parent.createFolder(name);
}

function getChildFolder_(parent, name) {
  var it = parent.getFoldersByName(name);
  if (!it.hasNext()) throw new Error('Mappa nem található: ' + name);
  return it.next();
}

function nextOrderId_(year) {
  return 'ORD-' + year + '-' + Utilities.formatDate(new Date(), Session.getScriptTimeZone(), 'HHmmss');
}

function openOrdersSheet_() {
  var config = cfg_();
  if (config.SPREADSHEET_ID) return SpreadsheetApp.openById(config.SPREADSHEET_ID).getSheets()[0];
  var files = DriveApp.getFilesByName(config.SPREADSHEET_NAME);
  var ss = files.hasNext() ? SpreadsheetApp.open(files.next()) : SpreadsheetApp.create(config.SPREADSHEET_NAME);
  return ss.getSheets()[0];
}

function normalizePaperSize_(value) {
  var v = String(value || '').toUpperCase();
  if (v === 'A3') return 'A3';
  if (v === 'A5') return 'A5';
  return 'A4';
}

function normalizePrintFinish_(value) {
  var v = String(value || '').toLowerCase();
  if (v === 'matt' || v === 'matte') return 'matt';
  return 'fenyes';
}

/** Identical calendars ordered; always at least 1. */
function normalizeQuantity_(value) {
  var n = Math.floor(Number(value));
  if (!isFinite(n) || n < 1) return 1;
  if (n > 99) return 99;
  return n;
}

function maxPhotosForPaper_(paperSize) {
  return normalizePaperSize_(paperSize) === 'A5'
    ? MAX_PHOTOS_PER_MONTH_A5
    : MAX_PHOTOS_PER_MONTH_DEFAULT;
}

function sheetRowValues_(record) {
  return [
    record.orderId,
    record.createdAt,
    record.fullName,
    record.phone,
    record.email,
    record.calendarYear,
    record.status,
    (record.photos || []).length,
    (record.events || []).length,
    record.driveFolderUrl,
    record.updatedAt || record.createdAt,
    record.directFromOffice ? 'YES' : 'NO',
    normalizePaperSize_(record.paperSize),
    record.calendarFormatPref || 'portrait',
    normalizePrintFinish_(record.printFinish),
    normalizeQuantity_(record.quantity)
  ];
}

var SHEET_COLUMN_COUNT_ = 16;

function ensureSheetHeaders_(sheet) {
  if (sheet.getLastRow() === 0) {
    sheet.appendRow([
      'Order ID', 'Submission date', 'Customer name', 'Phone number', 'Email', 'Calendar year',
      'Order status', 'Number of photographs', 'Number of events', 'Google Drive folder URL', 'Last modification date',
      'Direct from office', 'Paper size', 'Orientation', 'Print finish', 'Quantity'
    ]);
    return;
  }
  // Backfill header for older sheets.
  var headers = sheet.getRange(1, 1, 1, Math.max(SHEET_COLUMN_COUNT_, sheet.getLastColumn())).getValues()[0];
  if (!headers[11] || String(headers[11]).indexOf('office') < 0) {
    sheet.getRange(1, 12).setValue('Direct from office');
  }
  if (!headers[12] || String(headers[12]).toLowerCase().indexOf('paper') < 0) {
    sheet.getRange(1, 13).setValue('Paper size');
  }
  if (!headers[13] || String(headers[13]).toLowerCase().indexOf('orient') < 0) {
    sheet.getRange(1, 14).setValue('Orientation');
  }
  if (!headers[14] || String(headers[14]).toLowerCase().indexOf('finish') < 0) {
    sheet.getRange(1, 15).setValue('Print finish');
  }
  if (!headers[15] || String(headers[15]).toLowerCase().indexOf('quant') < 0) {
    sheet.getRange(1, 16).setValue('Quantity');
  }
}

function appendSheetRow_(record) {
  var sheet = openOrdersSheet_();
  ensureSheetHeaders_(sheet);
  sheet.appendRow(sheetRowValues_(record));
}

function updateSheetRow_(record) {
  var sheet = openOrdersSheet_();
  ensureSheetHeaders_(sheet);
  var data = sheet.getDataRange().getValues();
  var values = sheetRowValues_(record);
  for (var r = 1; r < data.length; r++) {
    if (String(data[r][0]) === String(record.orderId)) {
      sheet.getRange(r + 1, 1, 1, SHEET_COLUMN_COUNT_).setValues([values]);
      return;
    }
  }
  appendSheetRow_(record);
}
