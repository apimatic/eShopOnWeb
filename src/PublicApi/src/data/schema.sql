CREATE TABLE IF NOT EXISTS catalog_brands (
  id INTEGER PRIMARY KEY,
  brand TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS catalog_types (
  id INTEGER PRIMARY KEY,
  type TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS catalog_items (
  id INTEGER PRIMARY KEY,
  name TEXT NOT NULL,
  description TEXT NOT NULL,
  price REAL NOT NULL,
  picture_uri TEXT,
  catalog_type_id INTEGER NOT NULL REFERENCES catalog_types (id),
  catalog_brand_id INTEGER NOT NULL REFERENCES catalog_brands (id)
);

CREATE TABLE IF NOT EXISTS users (
  id TEXT PRIMARY KEY,
  user_name TEXT NOT NULL UNIQUE COLLATE NOCASE,
  email TEXT NOT NULL,
  password_hash TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS user_roles (
  user_id TEXT NOT NULL REFERENCES users (id) ON DELETE CASCADE,
  role TEXT NOT NULL,
  PRIMARY KEY (user_id, role)
);
