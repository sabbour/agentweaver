ALTER TABLE {schema}.workflow_generation_jobs
    ADD COLUMN job_kind varchar(16) NOT NULL DEFAULT 'workflow'
        CHECK (job_kind IN ('workflow', 'work-plan')),
    ADD COLUMN workflow_job_id uuid,
    ADD COLUMN task_id varchar(256),
    ADD COLUMN task_revision bigint;

ALTER TABLE {schema}.workflow_generation_jobs
    ADD CONSTRAINT ck_workflow_generation_job_kind_identity
        CHECK (
            (job_kind = 'workflow' AND workflow_job_id IS NULL AND task_id IS NULL AND task_revision IS NULL)
            OR
            (job_kind = 'work-plan' AND workflow_job_id IS NOT NULL
             AND task_id IS NOT NULL AND task_revision > 0));

CREATE UNIQUE INDEX ux_work_plan_generation_jobs_exact_scope
    ON {schema}.workflow_generation_jobs
        (tenant_id, project_id, actor_issuer, actor_id, run_id, session_id, workflow_job_id,
         task_id, task_revision)
    WHERE job_kind = 'work-plan';
