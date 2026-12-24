# Building and deploying NumberSearch

`.github/workflows/numbersearch.yml` builds, tests and checks every push and pull request to master. When the
repository variable `DEPLOY_ENABLED` is `true` it also deploys, after an approval:

| App | Started by | Environment | Server |
| --- | --- | --- | --- |
| mvc, ops | push to master, or a manual run | `production-web` | acceleratenetworks.com |
| ingest | manual run only | `production-web` | acceleratenetworks.com |
| messaging | manual run only | `production-messaging` | sms.callpipe.com |

## Rules that keep credentials private

This repository is public, and so are its logs and artifacts.

1. No application password is ever a GitHub secret. Builds hold the empty `appsettings.json` of the repository.
2. Production settings live in `/etc/numbersearch/<app>.env` (root, 0600), outside the deployed folder. systemd
   passes them to the app as environment variables such as `ConnectionStrings__PostgresqlProd`.
3. `check_secrets.py` runs on the source before the build, and on every build before the upload. It fails on a
   filled setting, on a settings file that differs from the repository, on key files, and on what gitleaks finds.
4. The only GitHub secrets are two SSH keys, used in the deploy job after the approval. Pull requests never get them.

Tests that need credentials (`Integration`, `Ingest` and `Functional`) do not run on GitHub. They write to the
production database and Invoice Ninja, so run them on a trusted machine with `dotnet user-secrets` before a release.

## How a deployment works

The deploy key can only run `numbersearch-gate`, which allows `deploy <app> <sha256>` and `rollback <app>`. The
service is stopped during the swap, logs and MMS part files move along, the previous build is kept, and a build that
does not answer is rolled back. Every Ingest deployment restarts its 24 hour timer. The services run as root, so
whoever can deploy a build can run code as root: protect the approval, and move the services to their own user later.

To change a password, edit `/etc/numbersearch/<app>.env` and restart the service.

## Why this design

- Hosted runner with a forced-command SSH key (chosen): free for a public repository, a clean machine for every run,
  and port 22 is already reachable, as it was for Azure. GitHub holds one narrow key for each server.
- Self-hosted runner: no inbound SSH, but on a public repository a pull request can run its own code on the runner,
  inside our network. GitHub advises against it.
- Pull model, where the server fetches a signed release: GitHub would hold no key at all, but every server needs a
  timer, signature checks and its own reporting. A good next step, not needed to stop the leak.
- OIDC: our servers have nothing that accepts it, so the key cannot be avoided that way.
- Private repository: old exposure stays exposed, required reviewers then need GitHub Enterprise, minutes count
  against the plan, and secret scanning becomes a paid add-on. Stay public and keep credentials out.

## Setup on each server (as root)

    install -m 755 numbersearch-gate numbersearch-deploy numbersearch-settings /usr/local/sbin/
    adduser --system --group --shell /bin/bash --home /var/lib/numbersearch-deploy deploy
    echo 'deploy ALL=(root) NOPASSWD: /usr/local/sbin/numbersearch-deploy' > /etc/sudoers.d/numbersearch-deploy
    chmod 440 /etc/sudoers.d/numbersearch-deploy && visudo -c
    install -d -m 700 /etc/numbersearch

Allow the key in `/var/lib/numbersearch-deploy/.ssh/authorized_keys` (folder 0700, file 0600, owner deploy), a
different key for each server:

    restrict,command="/usr/local/sbin/numbersearch-gate" ssh-ed25519 AAAA... github-actions

For each app, save the live settings and let the service read them. `shipped.json` is `appsettings.json` from the
repository; Ingest has none of its own and ships the one of NumberSearch.Mvc. Only names are printed:

    numbersearch-settings /var/www/NumberSearch.Mvc/appsettings.json shipped.json /etc/numbersearch/mvc.env
    mkdir -p /etc/systemd/system/numbersearch.service.d
    printf '[Service]\nEnvironmentFile=/etc/numbersearch/mvc.env\n' > /etc/systemd/system/numbersearch.service.d/settings.conf
    systemctl daemon-reload

The units are `numbersearch`, `numbersearchops`, `numbersearchingest` and `messaging`. Ingest reads environment
variables only from the version in this branch on.

## Setup on GitHub

- Environments `production-web` and `production-messaging`: required reviewer, deployment branch `master` only, no
  administrator bypass, and the secret `DEPLOY_SSH_KEY` (the private key for that server). Create them before setting
  `DEPLOY_ENABLED`, because GitHub creates a missing environment without protection.
- Actions, General: approval for all external contributors, read-only workflow permissions.
- Code security: secret scanning and push protection.
- Branch rule for master: pull request, the check `build`, no force push.

## Emergency fix without GitHub

    deploy/deploy-from-workstation.sh mvc                    # the server is set up as above
    deploy/deploy-from-workstation.sh mvc --keep-settings    # the server is not set up yet

## Moving from Azure DevOps

Azure writes the production settings into public artifacts, so it must not build again, and both systems must never
be able to deploy.

1. Until this is done, open no pull request to master and push nothing to master: both start an Azure build. In Azure
   DevOps open the pipeline "Linux", Edit, then the menu, Triggers: check "Override the YAML continuous
   integration trigger from here" and disable it, and do the same for pull requests. The permission "Edit build
   pipeline" covers triggers. Also set Settings, "Processing of new run requests" to Disabled if the account may, and
   disable releases 1 to 4. Without new builds the releases have nothing to start from.
   This branch also sets `trigger: none` and `pr: none` in `azure-pipelines-linux.yml`. An owner of the GitHub
   organisation can lock Azure out without any Azure permission by suspending the Azure Pipelines app.
2. Set up the servers and GitHub as above, with replaced passwords.
3. Merge this branch, and check that `build` passes and no Azure run appears.
4. Set `DEPLOY_ENABLED` to `true`. Run the workflow by hand for ops, and for mvc once ops is good.
   The health check only sees that the app answers, not that its settings work, so open an order in Ops and search for
   a number on the website after each one. Deploy messaging and
   ingest from here when they next need a release.
5. Remove the Azure key from `/root/.ssh/authorized_keys` on both servers, and delete the `azure-pipelines*.yml` files.

To go back, do not turn Azure on again. Set `DEPLOY_ENABLED` to `false`, cancel waiting runs, run
`numbersearch-deploy rollback <app>` on the server, and use the workstation script for further fixes.
