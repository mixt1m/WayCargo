using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

using Npgsql;

namespace WayCargo.Documents.Infrastructure;

// Owns only the migration history of the documents schema; reads and writes use parameterized SQL.
public sealed class DocumentsDbContext(DbContextOptions<DocumentsDbContext> options) : DbContext(options)
{
    public const string Schema = "documents";

    public static void Configure(DbContextOptionsBuilder options, NpgsqlDataSource dataSource) =>
        options.UseNpgsql(dataSource, provider => provider.MigrationsHistoryTable("__ef_migrations", Schema));
}

[DbContext(typeof(DocumentsDbContext))]
[Migration("20261209220000_InitialDocuments")]
public sealed class InitialDocuments : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE SCHEMA IF NOT EXISTS documents;

        CREATE TABLE documents.documents (
            id uuid CONSTRAINT pk_documents PRIMARY KEY,
            version bigint NOT NULL CONSTRAINT ck_documents_version CHECK (version > 0),
            owner_id uuid NOT NULL,
            subject_id uuid NOT NULL,
            purpose text NOT NULL CONSTRAINT ck_documents_purpose
                CHECK (purpose IN ('DriverLicense','VehicleDocument','DeliveryEvidence','DisputeEvidence')),
            state text NOT NULL CONSTRAINT ck_documents_state
                CHECK (state IN ('Pending','Approved','Rejected','Available')),
            object_key varchar(200) NOT NULL CONSTRAINT ux_documents_object_key UNIQUE,
            format text NOT NULL CONSTRAINT ck_documents_format CHECK (format IN ('Pdf','Jpeg','Png')),
            size_bytes integer NOT NULL CONSTRAINT ck_documents_size CHECK (size_bytes BETWEEN 1 AND 10000000),
            sha256 char(64) NOT NULL,
            created_at timestamptz NOT NULL,
            reviewer_id uuid,
            reviewed_at timestamptz,
            rejection_reason varchar(500),
            CONSTRAINT ck_documents_state_purpose CHECK ((state = 'Available')
                = (purpose IN ('DeliveryEvidence','DisputeEvidence'))),
            CONSTRAINT ck_documents_review CHECK ((state IN ('Approved','Rejected'))
                = (reviewer_id IS NOT NULL AND reviewed_at IS NOT NULL)),
            CONSTRAINT ck_documents_reason CHECK ((state = 'Rejected') = (rejection_reason IS NOT NULL))
        );
        CREATE INDEX ix_documents_owner ON documents.documents (owner_id, id);
        CREATE INDEX ix_documents_subject ON documents.documents (subject_id, purpose, id);

        -- One current document per checked subject; replacement and decisions lock this row.
        CREATE TABLE documents.subjects (
            purpose text NOT NULL CONSTRAINT ck_subjects_purpose
                CHECK (purpose IN ('DriverLicense','VehicleDocument')),
            subject_id uuid NOT NULL,
            document_id uuid CONSTRAINT fk_subjects_documents REFERENCES documents.documents (id),
            version bigint NOT NULL CONSTRAINT ck_subjects_version CHECK (version > 0),
            CONSTRAINT pk_subjects PRIMARY KEY (purpose, subject_id)
        );
        CREATE UNIQUE INDEX ux_subjects_document ON documents.subjects (document_id);

        -- Written before an object is stored and removed with its metadata.
        CREATE TABLE documents.upload_intents (
            object_key varchar(200) CONSTRAINT pk_upload_intents PRIMARY KEY,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        CREATE INDEX ix_upload_intents_created ON documents.upload_intents (created_at, object_key);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE IF EXISTS documents.upload_intents;
        DROP TABLE IF EXISTS documents.subjects;
        DROP TABLE IF EXISTS documents.documents;
        """);
}
