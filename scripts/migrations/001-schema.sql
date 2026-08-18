CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY ("MigrationId")
);

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260403091309_InitialCreate') THEN
    CREATE TABLE campaigns (
        id uuid NOT NULL,
        name character varying(200) NOT NULL,
        status character varying(20) NOT NULL,
        price numeric(18,2) NOT NULL,
        initial_stock integer NOT NULL,
        max_per_user integer NOT NULL,
        shard_count integer NOT NULL,
        starts_at timestamp with time zone NOT NULL,
        ends_at timestamp with time zone NOT NULL,
        created_at timestamp with time zone NOT NULL DEFAULT (NOW()),
        CONSTRAINT "PK_campaigns" PRIMARY KEY (id)
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260403091309_InitialCreate') THEN
    CREATE TABLE orders (
        id uuid NOT NULL,
        user_id uuid NOT NULL,
        campaign_id uuid NOT NULL,
        status character varying(20) NOT NULL,
        locked_price numeric(18,2) NOT NULL,
        expires_at timestamp with time zone NOT NULL,
        created_at timestamp with time zone NOT NULL DEFAULT (NOW()),
        CONSTRAINT "PK_orders" PRIMARY KEY (id),
        CONSTRAINT "FK_orders_campaigns_campaign_id" FOREIGN KEY (campaign_id) REFERENCES campaigns (id) ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260403091309_InitialCreate') THEN
    CREATE TABLE order_transitions (
        id uuid NOT NULL,
        order_id uuid NOT NULL,
        from_status character varying(20),
        to_status character varying(20) NOT NULL,
        triggered_by character varying(50) NOT NULL,
        "Reason" character varying(500),
        created_at timestamp with time zone NOT NULL DEFAULT (NOW()),
        CONSTRAINT "PK_order_transitions" PRIMARY KEY (id),
        CONSTRAINT "FK_order_transitions_orders_order_id" FOREIGN KEY (order_id) REFERENCES orders (id) ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260403091309_InitialCreate') THEN
    CREATE INDEX "IX_order_transitions_order_id" ON order_transitions (order_id);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260403091309_InitialCreate') THEN
    CREATE INDEX "IX_orders_campaign_id" ON orders (campaign_id);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260403091309_InitialCreate') THEN
    CREATE INDEX "IX_orders_status_expires_at" ON orders (status, expires_at) WHERE status IN ('Reserved', 'Paying');
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260403091309_InitialCreate') THEN
    CREATE UNIQUE INDEX "IX_orders_user_id_campaign_id" ON orders (user_id, campaign_id);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260403091309_InitialCreate') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20260403091309_InitialCreate', '8.0.11');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260404180418_ChangeResultType') THEN
    ALTER TABLE order_transitions RENAME COLUMN "Reason" TO reason;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260404180418_ChangeResultType') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20260404180418_ChangeResultType', '8.0.11');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260506225327_Phase2Schema') THEN
    DROP INDEX "IX_orders_campaign_id";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260506225327_Phase2Schema') THEN
    ALTER TABLE orders ADD cancel_reason character varying(500);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260506225327_Phase2Schema') THEN
    ALTER TABLE orders ADD cancelled_at timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260506225327_Phase2Schema') THEN
    ALTER TABLE orders ADD confirmed_at timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260506225327_Phase2Schema') THEN
    ALTER TABLE orders ADD extended boolean NOT NULL DEFAULT FALSE;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260506225327_Phase2Schema') THEN
    ALTER TABLE orders ADD from_waitlist boolean NOT NULL DEFAULT FALSE;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260506225327_Phase2Schema') THEN
    ALTER TABLE orders ADD payment_attempt_count integer NOT NULL DEFAULT 0;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260506225327_Phase2Schema') THEN
    CREATE TABLE campaign_transitions (
        id uuid NOT NULL,
        campaign_id uuid NOT NULL,
        from_status character varying(20),
        to_status character varying(20) NOT NULL,
        triggered_by character varying(50) NOT NULL,
        reason character varying(500),
        created_at timestamp with time zone NOT NULL DEFAULT (NOW()),
        CONSTRAINT "PK_campaign_transitions" PRIMARY KEY (id),
        CONSTRAINT "FK_campaign_transitions_campaigns_campaign_id" FOREIGN KEY (campaign_id) REFERENCES campaigns (id) ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260506225327_Phase2Schema') THEN
    CREATE TABLE payment_logs (
        id uuid NOT NULL,
        order_id uuid NOT NULL,
        idempotency_key character varying(100) NOT NULL,
        attempt_number integer NOT NULL,
        status character varying(20) NOT NULL,
        amount numeric(18,2) NOT NULL,
        gateway_ref character varying(100),
        gateway_response jsonb,
        created_at timestamp with time zone NOT NULL DEFAULT (NOW()),
        CONSTRAINT "PK_payment_logs" PRIMARY KEY (id),
        CONSTRAINT "FK_payment_logs_orders_order_id" FOREIGN KEY (order_id) REFERENCES orders (id) ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260506225327_Phase2Schema') THEN
    CREATE TABLE waitlist (
        id uuid NOT NULL,
        user_id uuid NOT NULL,
        campaign_id uuid NOT NULL,
        registered_at timestamp with time zone NOT NULL DEFAULT (NOW()),
        notified_at timestamp with time zone,
        round_count integer NOT NULL DEFAULT 0,
        status character varying(20) NOT NULL,
        CONSTRAINT "PK_waitlist" PRIMARY KEY (id),
        CONSTRAINT "FK_waitlist_campaigns_campaign_id" FOREIGN KEY (campaign_id) REFERENCES campaigns (id) ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260506225327_Phase2Schema') THEN
    CREATE INDEX "IX_orders_campaign_id_status" ON orders (campaign_id, status);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260506225327_Phase2Schema') THEN
    CREATE INDEX "IX_campaign_transitions_campaign_id" ON campaign_transitions (campaign_id);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260506225327_Phase2Schema') THEN
    CREATE UNIQUE INDEX "IX_payment_logs_idempotency_key" ON payment_logs (idempotency_key);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260506225327_Phase2Schema') THEN
    CREATE INDEX "IX_payment_logs_order_id" ON payment_logs (order_id);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260506225327_Phase2Schema') THEN
    CREATE INDEX "IX_waitlist_campaign_id_registered_at" ON waitlist (campaign_id, registered_at) WHERE status = 'Waiting';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260506225327_Phase2Schema') THEN
    CREATE UNIQUE INDEX "IX_waitlist_user_id_campaign_id" ON waitlist (user_id, campaign_id);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260506225327_Phase2Schema') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20260506225327_Phase2Schema', '8.0.11');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260808161603_AddRegistrations') THEN
    CREATE TABLE registrations (
        id uuid NOT NULL,
        user_id uuid NOT NULL,
        campaign_id uuid NOT NULL,
        registered_at timestamp with time zone NOT NULL DEFAULT (NOW()),
        CONSTRAINT "PK_registrations" PRIMARY KEY (id),
        CONSTRAINT "FK_registrations_campaigns_campaign_id" FOREIGN KEY (campaign_id) REFERENCES campaigns (id) ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260808161603_AddRegistrations') THEN
    CREATE INDEX "IX_registrations_campaign_id" ON registrations (campaign_id);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260808161603_AddRegistrations') THEN
    CREATE UNIQUE INDEX "IX_registrations_user_id_campaign_id" ON registrations (user_id, campaign_id);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260808161603_AddRegistrations') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20260808161603_AddRegistrations', '8.0.11');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260809155937_AddWaitlistRoundCountAndOrderTransitionIndexes') THEN
    DROP INDEX "IX_order_transitions_order_id";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260809155937_AddWaitlistRoundCountAndOrderTransitionIndexes') THEN
    CREATE INDEX "IX_waitlist_campaign_id_round_count" ON waitlist (campaign_id, round_count) WHERE status = 'Waiting';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260809155937_AddWaitlistRoundCountAndOrderTransitionIndexes') THEN
    CREATE INDEX "IX_order_transitions_order_id_created_at" ON order_transitions (order_id, created_at);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260809155937_AddWaitlistRoundCountAndOrderTransitionIndexes') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20260809155937_AddWaitlistRoundCountAndOrderTransitionIndexes', '8.0.11');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;


DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260810053528_AddOrderStockShardId') THEN
    ALTER TABLE orders ADD stock_shard_id integer;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260810053528_AddOrderStockShardId') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20260810053528_AddOrderStockShardId', '8.0.11');
    END IF;
END $EF$;
COMMIT;

