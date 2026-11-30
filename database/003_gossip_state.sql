
-- Estado local do gerenciador de réplica.
-- Cada PostgreSQL possui somente uma linha nesta tabela.
CREATE TABLE IF NOT EXISTS gossip_replica_state (
    singleton_id SMALLINT PRIMARY KEY
        DEFAULT 1 CHECK (singleton_id = 1),

    node_id INTEGER NOT NULL
        CHECK (node_id BETWEEN 1 AND 3),

    applied_clock BIGINT[] NOT NULL
        DEFAULT ARRAY[0, 0, 0]::BIGINT[],

    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),

    CONSTRAINT ck_gossip_applied_clock CHECK (
        array_ndims(applied_clock) = 1
        AND cardinality(applied_clock) = 3
        AND array_position(applied_clock, NULL) IS NULL
        AND applied_clock[1] >= 0
        AND applied_clock[2] >= 0
        AND applied_clock[3] >= 0
    )
);


-- Log das atualizações Gossip.
-- Uma atualização pode estar recebida, mas ainda não aplicada.
CREATE TABLE IF NOT EXISTS gossip_update_log (
    event_id UUID PRIMARY KEY,

    sensor_id VARCHAR(50) NOT NULL
        REFERENCES sensors(sensor_id),

    value DOUBLE PRECISION NOT NULL,
    collected_at TIMESTAMPTZ NOT NULL,

    origin_node_id INTEGER NOT NULL
        CHECK (origin_node_id BETWEEN 1 AND 3),

    origin_sequence BIGINT NOT NULL
        CHECK (origin_sequence > 0),

    vector_clock BIGINT[] NOT NULL,

    received_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    applied_at TIMESTAMPTZ,

    CONSTRAINT uq_gossip_origin_sequence
        UNIQUE (origin_node_id, origin_sequence),

    CONSTRAINT ck_gossip_update_clock CHECK (
        array_ndims(vector_clock) = 1
        AND cardinality(vector_clock) = 3
        AND array_position(vector_clock, NULL) IS NULL
        AND vector_clock[1] >= 0
        AND vector_clock[2] >= 0
        AND vector_clock[3] >= 0
    ),

    CONSTRAINT ck_gossip_origin_clock CHECK (
        vector_clock[origin_node_id] = origin_sequence
    )
);


-- Facilita localizar atualizações aguardando aplicação.
CREATE INDEX IF NOT EXISTS idx_gossip_pending_updates
ON gossip_update_log(received_at)
WHERE applied_at IS NULL;


-- Último estado conhecido dos outros gerenciadores de réplica.
CREATE TABLE IF NOT EXISTS gossip_peer_knowledge (
    peer_node_id INTEGER PRIMARY KEY
        CHECK (peer_node_id BETWEEN 1 AND 3),

    known_clock BIGINT[] NOT NULL,
    last_seen_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),

    CONSTRAINT ck_gossip_peer_clock CHECK (
        array_ndims(known_clock) = 1
        AND cardinality(known_clock) = 3
        AND array_position(known_clock, NULL) IS NULL
        AND known_clock[1] >= 0
        AND known_clock[2] >= 0
        AND known_clock[3] >= 0
    )
);
