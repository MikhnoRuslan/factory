-- Deleting a project from the factory (its repository is left alone): the memory journal stays append-only, except
-- that the project's own events go with the project. ProjectRepository.DeleteAsync names the project it deletes in
-- the transaction-local setting factory.deleting_project; nothing else may update or delete an event.
CREATE OR REPLACE FUNCTION memory_events_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'DELETE' AND current_setting('factory.deleting_project', true) = OLD.project_id::text THEN
        RETURN OLD;
    END IF;

    RAISE EXCEPTION 'memory_events is append-only';
END
$$;
