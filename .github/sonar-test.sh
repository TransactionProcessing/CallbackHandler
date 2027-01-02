#!/usr/bin/env bash
set -euo pipefail

if [ "$GITHUB_EVENT_NAME" = "pull_request" ] || [ "$GITHUB_EVENT_NAME" = "push" ]; then
  mkdir -p TestResults/sonar
  for project in \
    "CallbackHandler.BusinessLogic.Tests/CallbackHandler.BusinessLogic.Tests.csproj" \
    "CallbackHandler.CallbackMessageAggregate.Tests/CallbackHandler.CallbackMessageAggregate.Tests.csproj" \
    "CallbackHandler.Tests/CallbackHandler.Tests.csproj"; do
    results="$GITHUB_WORKSPACE/TestResults/sonar/$(basename "$project" .csproj)"
    dotnet test --project "$project" --configuration Release --no-build --no-restore --results-directory "$results" \
      --coverlet --coverlet-output-format opencover
    if ! find "$results" -type f -name '*opencover*.xml' -print -quit | grep -q .; then
      echo "Coverage report missing for $project" >&2
      exit 1
    fi
  done
fi
