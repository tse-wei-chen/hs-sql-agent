PRAGMA foreign_keys = ON;
BEGIN;
CREATE TABLE customers (
  id INTEGER PRIMARY KEY,
  name TEXT NOT NULL,
  region TEXT NOT NULL
);
CREATE TABLE products (
  id INTEGER PRIMARY KEY,
  name TEXT NOT NULL,
  price_cents INTEGER NOT NULL CHECK (price_cents >= 0)
);
CREATE TABLE orders (
  id INTEGER PRIMARY KEY,
  customer_id INTEGER NOT NULL REFERENCES customers(id),
  ordered_on TEXT NOT NULL,
  status TEXT NOT NULL CHECK (status IN ('paid', 'pending', 'cancelled')),
  total_cents INTEGER NOT NULL CHECK (total_cents >= 0)
);
CREATE TABLE order_items (
  id INTEGER PRIMARY KEY,
  order_id INTEGER NOT NULL REFERENCES orders(id),
  product_id INTEGER NOT NULL REFERENCES products(id),
  quantity INTEGER NOT NULL CHECK (quantity > 0),
  unit_price_cents INTEGER NOT NULL CHECK (unit_price_cents >= 0)
);
INSERT INTO customers VALUES
  (1, 'Acme Demo', 'North'), (2, 'Northwind Demo', 'East'), (3, 'Contoso Demo', 'South');
INSERT INTO products VALUES
  (1, 'Notebook', 1200), (2, 'Desk lamp', 3500), (3, 'Pen set', 800);
INSERT INTO orders VALUES
  (1001, 1, '2026-01-05', 'paid', 2400),
  (1002, 1, '2026-02-10', 'paid', 4300),
  (1003, 2, '2026-02-15', 'pending', 3500),
  (1004, 3, '2026-03-01', 'cancelled', 2000);
INSERT INTO order_items VALUES
  (1, 1001, 1, 2, 1200), (2, 1002, 2, 1, 3500), (3, 1002, 3, 1, 800),
  (4, 1003, 2, 1, 3500), (5, 1004, 1, 1, 1200), (6, 1004, 3, 1, 800);
COMMIT;
