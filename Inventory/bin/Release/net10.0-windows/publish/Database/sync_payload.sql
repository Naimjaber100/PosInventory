-- Sync to the online database: the JSON of each record that is sent (see sync_outbox.sql for what is queued).
--
-- A record is sent with ALL its columns (to_jsonb of the row): a column that a later script adds goes online too,
-- without editing this file. Only what must never leave the shop is removed:
--   users: password_hash, must_change_password
-- Documents are sent whole, their rows inside:
--   product          + packagings, bundle_items
--   sale / refund    + lines, components, payments
--   purchase         + lines                          (purchase returns too: doc_type 2)
--   stock_adjustment + lines
--   customer_payment + allocations
--   stock            = { product_id, stock_qty, avg_cost } only
--   company          logo as base64 (NULL when there is none)
-- NULL when the record is gone or is a draft (its outbox row then becomes a 'delete' or is never sent).
--
-- Safe to re-run. Apply after sync_outbox.sql.
-- Apply:  psql -h localhost -U postgres -d Pos -f sync_payload.sql

-- ---------------------------------------------------------------------------
-- One record as JSON
-- ---------------------------------------------------------------------------
CREATE OR REPLACE FUNCTION public.fn_sync_payload(p_entity text, p_key text)
RETURNS jsonb
LANGUAGE plpgsql STABLE
AS $$
DECLARE
    v_id   integer;
    v_data jsonb;
BEGIN
    IF p_entity <> 'currency' THEN
        v_id := p_key::integer;
    END IF;

    CASE p_entity
    WHEN 'company' THEN
        SELECT (to_jsonb(c) - 'logo')
               || jsonb_build_object('logo', replace(encode(c.logo, 'base64'), E'\n', ''))
        INTO v_data FROM company c WHERE c.company_id = v_id;

    WHEN 'currency' THEN
        SELECT to_jsonb(c) INTO v_data FROM currencies c WHERE c.code = p_key;
    WHEN 'exchange_rate' THEN
        SELECT to_jsonb(r) INTO v_data FROM exchange_rates r WHERE r.rate_id = v_id;
    WHEN 'user' THEN
        SELECT to_jsonb(u) - 'password_hash' - 'must_change_password' INTO v_data FROM users u WHERE u.user_id = v_id;
    WHEN 'register' THEN
        SELECT to_jsonb(r) INTO v_data FROM registers r WHERE r.register_id = v_id;
    WHEN 'category' THEN
        SELECT to_jsonb(c) INTO v_data FROM categories c WHERE c.category_id = v_id;
    WHEN 'customer' THEN
        SELECT to_jsonb(c) INTO v_data FROM customers c WHERE c.customer_id = v_id;
    WHEN 'supplier' THEN
        SELECT to_jsonb(s) INTO v_data FROM suppliers s WHERE s.supplier_id = v_id;
    WHEN 'shift' THEN
        SELECT to_jsonb(s) INTO v_data FROM shifts s WHERE s.shift_id = v_id;
    WHEN 'supplier_payment' THEN
        SELECT to_jsonb(p) INTO v_data FROM supplier_payments p WHERE p.payment_id = v_id;

    WHEN 'product' THEN
        SELECT to_jsonb(p) || jsonb_build_object(
                   'packagings',   coalesce((SELECT jsonb_agg(to_jsonb(pp) ORDER BY pp.packaging_id)
                                             FROM product_packaging pp WHERE pp.product_id = p.product_id), '[]'::jsonb),
                   'bundle_items', coalesce((SELECT jsonb_agg(to_jsonb(b) ORDER BY b.component_product_id)
                                             FROM bundle_items b WHERE b.bundle_product_id = p.product_id), '[]'::jsonb))
        INTO v_data FROM products p WHERE p.product_id = v_id;

    WHEN 'stock' THEN
        SELECT jsonb_build_object('product_id', p.product_id, 'stock_qty', p.stock_qty, 'avg_cost', p.avg_cost)
        INTO v_data FROM products p WHERE p.product_id = v_id;

    WHEN 'sale', 'refund' THEN
        SELECT to_jsonb(s) || jsonb_build_object(
                   'lines',      coalesce((SELECT jsonb_agg(to_jsonb(l) ORDER BY l.line_no, l.sale_line_id)
                                           FROM sales_lines l WHERE l.sale_id = s.sale_id), '[]'::jsonb),
                   'components', coalesce((SELECT jsonb_agg(to_jsonb(c) ORDER BY c.sale_line_id, c.product_id)
                                           FROM sales_line_components c
                                           JOIN sales_lines l ON l.sale_line_id = c.sale_line_id
                                           WHERE l.sale_id = s.sale_id), '[]'::jsonb),
                   'payments',   coalesce((SELECT jsonb_agg(to_jsonb(p) ORDER BY p.payment_id)
                                           FROM sales_payments p WHERE p.sale_id = s.sale_id), '[]'::jsonb))
        INTO v_data FROM sales_invoices s WHERE s.sale_id = v_id AND s.status <> 0;

    WHEN 'purchase' THEN
        SELECT to_jsonb(h) || jsonb_build_object(
                   'lines', coalesce((SELECT jsonb_agg(to_jsonb(l) ORDER BY l.purchase_line_id)
                                      FROM purchase_lines l WHERE l.purchase_id = h.purchase_id), '[]'::jsonb))
        INTO v_data FROM purchase_invoices h WHERE h.purchase_id = v_id AND h.status <> 0;

    WHEN 'stock_adjustment' THEN
        SELECT to_jsonb(h) || jsonb_build_object(
                   'lines', coalesce((SELECT jsonb_agg(to_jsonb(l) ORDER BY l.adjustment_line_id)
                                      FROM stock_adjustment_lines l WHERE l.adjustment_id = h.adjustment_id), '[]'::jsonb))
        INTO v_data FROM stock_adjustments h WHERE h.adjustment_id = v_id AND h.status <> 0;

    WHEN 'customer_payment' THEN
        SELECT to_jsonb(p) || jsonb_build_object(
                   'allocations', coalesce((SELECT jsonb_agg(to_jsonb(a) ORDER BY a.sale_id)
                                            FROM customer_payment_allocations a WHERE a.payment_id = p.payment_id), '[]'::jsonb))
        INTO v_data FROM customer_payments p WHERE p.payment_id = v_id;

    ELSE
        RAISE EXCEPTION 'fn_sync_payload: unknown entity "%"', p_entity;
    END CASE;

    RETURN v_data;
END $$;

-- ---------------------------------------------------------------------------
-- For the sync worker: the next waiting records WITH their JSON, in one call and one snapshot (a record's
-- version and its data are read together: a change made after this call has another version, see fn_sync_mark_sent).
-- data is NULL for a 'delete', and for an 'upsert' whose record is gone.
-- ---------------------------------------------------------------------------
CREATE OR REPLACE FUNCTION public.fn_sync_read_batch(p_limit integer, p_entities text[])
RETURNS TABLE (outbox_id bigint, entity varchar, record_key varchar, operation varchar, version integer, data jsonb)
LANGUAGE sql STABLE
AS $$
    SELECT b.outbox_id, b.entity, b.record_key, b.operation, b.version,
           CASE WHEN b.operation = 'upsert' THEN fn_sync_payload(b.entity, b.record_key) END
    FROM fn_sync_next_batch(p_limit, p_entities) WITH ORDINALITY AS b(outbox_id, entity, record_key, operation, version, n)
    ORDER BY b.n;
$$;
