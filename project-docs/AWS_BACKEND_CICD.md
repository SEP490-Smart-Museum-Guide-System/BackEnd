# Backend CI/CD on AWS

A push to `main` runs the Release build and backend checks in `.github/workflows/ci.yml`. When CI passes, GitHub Actions builds a self-contained Linux x64 API package and publishes it to the existing private release bucket under `ci/`. The deploy job uses GitHub OIDC and requires no GitHub secret.

The IAM role `smgs-github-main-deploy` trusts this repository's `Backend CI` workflow on `main`. Its deployment access is scoped to the `ci/` release prefix, the `SMGS-DeployBackend` SSM document, and EC2 instance `i-0ec36e30e56890c52` in Mumbai (`ap-south-1`). EC2 must be running and online in Systems Manager.

The SSM document runs the script maintained at `scripts/deploy-backend-ec2.sh`. After changing the script, update the SSM document and promote the revised document version to default. Its `revision` and `digest` parameters are exposed as `SSM_revision` and `SSM_digest` to the shell.

The workflow generates idempotent migration SQL after `20261127140000_AddMuseumCategories`, the established database baseline. The deployment keeps a PostgreSQL backup at `/opt/smgs-ci-before.dump` and verifies the API over HTTPS. On a failed verification it restores the previous API. Database changes committed before the failure remain in place, so new migrations must support the previous API during rollback. After a successful rollout the previous API is retained at `/opt/smgs-ci-previous`.
