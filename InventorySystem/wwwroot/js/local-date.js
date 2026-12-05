// The user's own calendar day for date boxes; toISOString() gives the UTC day, which is yesterday just after midnight.
window.localDate = (d = new Date()) => `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
