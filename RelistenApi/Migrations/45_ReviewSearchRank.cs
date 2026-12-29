using System;
using SimpleMigrations;

namespace Migrations;

[Migration(45, "Index ranked reviews and source lookups by show")]
public sealed class ReviewSearchRank : SqlFileMigration
{
    public ReviewSearchRank()
    {
        UseTransaction = false;
    }

    protected override void Up()
    {
        BuildIndex(
            "source_reviews_rank_idx",
            "045_review_search_rank.sql",
            "source_reviews USING btree (rating DESC NULLS LAST, length((COALESCE((title || ' — '::text), ''::text) || review)) DESC, uuid) WHERE (rating >= 10)"
        );
        BuildIndex(
            "sources_show_id_id_idx",
            "045_review_search_sources.sql",
            "sources USING btree (show_id, id)"
        );
    }

    private void BuildIndex(string name, string sqlFile, string definition)
    {
        // IF NOT EXISTS accepts any object with this name. Only reuse or
        // repair an operator prebuild that matches PostgreSQL's index definition.
        using var check = CreateCommand(
            $"""
            SELECT CASE
                WHEN i.indexrelid IS NULL OR
                     pg_get_indexdef(i.indexrelid) <> $ddl$CREATE INDEX {name} ON public.{definition}$ddl$
                    THEN 'unexpected'
                WHEN indisready AND indisvalid THEN 'ready'
                ELSE 'interrupted'
            END
            FROM pg_class c LEFT JOIN pg_index i ON i.indexrelid=c.oid
            WHERE c.oid=to_regclass('public.{name}')
            """,
            null
        );
        switch (check.ExecuteScalar())
        {
            case "ready":
                return;
            case "unexpected":
                throw new InvalidOperationException(
                    $"Unexpected definition for public.{name}. Check the prebuilt index before retrying migration 45."
                );
            case "interrupted":
                Execute($"DROP INDEX CONCURRENTLY public.{name}");
                break;
        }

        ExecuteSqlFile(sqlFile);

        // A concurrent prebuild may have claimed the name after our first check.
        if (check.ExecuteScalar() is not "ready")
        {
            throw new InvalidOperationException(
                $"Index public.{name} is missing, invalid or has an unexpected definition after the build."
            );
        }
    }
}
