#!/usr/bin/env bash
# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

# Restarts the Docker daemon on a GitHub-hosted runner after a change to /etc/docker/daemon.json, and waits until it
# answers.
#
# A job can restart Docker two or three times within a minute: the Docker Hub mirror action restarts it, then the
# deployment-boot job restarts it again to change the image store. On 2026-12-20 the second restart failed with "Job
# for docker.service failed" on pull request #3335, once in 60 runs, and the job printed nothing more. The likeliest
# cause is systemd's start limit, which refuses a unit started too often in a short window. Clearing the unit's failed
# state before each attempt resets that count, a short retry outlasts a daemon still shutting down, and the daemon's
# own log is printed if it still will not start, so the cause is on the job's page next time instead of a guess.
set -uo pipefail

for attempt in 1 2 3; do
  sudo systemctl reset-failed docker.service docker.socket 2> /dev/null || true
  if sudo systemctl restart docker; then
    for _ in $(seq 1 30); do
      if docker info > /dev/null 2>&1; then
        echo "Docker restarted (attempt $attempt)."
        exit 0
      fi
      sleep 1
    done
    echo "::warning::Docker restarted but did not answer within 30 seconds (attempt $attempt)."
  else
    echo "::warning::Docker did not restart (attempt $attempt)."
  fi
  sleep $((attempt * 5))
done

echo "::error::Docker did not restart after 3 attempts."
sudo systemctl status docker.service --no-pager || true
sudo journalctl -u docker.service -u docker.socket -n 80 --no-pager || true
exit 1
