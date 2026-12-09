CREATE INDEX ix_transactions_user_date_id
    ON public.transactions (user_id, operation_date DESC, id ASC);
