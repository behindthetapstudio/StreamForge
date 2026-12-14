#!/bin/bash
# StreamForge end to end on Azure (run in Azure Cloud Shell):  ./scripts/azure-live.sh <step>
#   deploy     everything in infra/main.bicep (about 10 minutes)
#   functions  build + deploy the Durable Functions pipeline
#   events     Event Grid: "a file landed in uploads" → the pipeline (Episode 14)
#   status     URLs, the transcoder's runs, the pipeline's functions
#   testlive   push a 60-second test pattern to the live server (needs ffmpeg)
#   delete     remove EVERYTHING (the resource group) so nothing is billed
set -euo pipefail
cd "$(dirname "$0")/.."
[ -f .live.env ] || echo "SUF=$(tr -dc a-z0-9 </dev/urandom | head -c 5)" > .live.env
source .live.env
LOC=${LOC:-centralindia}; RG=${RG:-rg-streamforge-live}; OWNER=${OWNER:-behindthetapstudio}
FN=func-streamforge-$SUF; ST=ststreamforge$SUF
say() { printf '\n\e[1;36m▶ %s\e[0m\n' "$*"; }
ok()  { printf '\e[32m✔ %s\e[0m\n' "$*"; }
out() { az deployment group show -g $RG -n streamforge --query "properties.outputs.$1.value" -o tsv; }
az config set extension.use_dynamic_install=yes_without_prompt core.only_show_errors=true -o none 2>/dev/null

case "${1:-}" in
deploy)
  say "Resource group $RG in $LOC (suffix $SUF)"
  az group create -n $RG -l $LOC --tags project=streamforge -o none && ok "$RG"
  for p in Microsoft.App Microsoft.ContainerService Microsoft.OperationalInsights Microsoft.CognitiveServices \
           Microsoft.Search Microsoft.SignalRService Microsoft.ServiceBus Microsoft.DocumentDB Microsoft.EventGrid Microsoft.Web; do
    az provider register -n $p -o none; done
  say "Bicep: 20+ resources, all on free tiers or pay-per-use"
  az deployment group create -g $RG -n streamforge -f infra/main.bicep \
     -p suffix=$SUF imageOwner=$OWNER cosmosFreeTier=${COSMOS_FREE:-true} -o none && ok "deployed"
  az resource list -g $RG --query "[].{name:name, type:type}" -o table ;;
functions)
  say "Durable Functions: publish + zip deploy"
  rm -rf /tmp/sf-fn && dotnet publish src/StreamForge.Processing -c Release -o /tmp/sf-fn --nologo -v q
  (cd /tmp/sf-fn && rm -f ../sf-fn.zip && zip -qr ../sf-fn.zip .)
  az functionapp deployment source config-zip -g $RG -n $FN --src /tmp/sf-fn.zip -o none && ok "deployed to $FN"
  az functionapp function list -g $RG -n $FN --query "[].name" -o tsv | sed 's#.*/#  • #' ;;
events)
  say "Event Grid: BlobCreated in 'uploads' → StartOnBlobCreated"
  az eventgrid system-topic create -g $RG -n egt-uploads -l $LOC --topic-type Microsoft.Storage.StorageAccounts \
     --source $(az storage account show -g $RG -n $ST --query id -o tsv) -o none && ok "system topic"
  az eventgrid system-topic event-subscription create -g $RG --system-topic-name egt-uploads -n to-pipeline \
     --endpoint-type azurefunction --endpoint $(az functionapp show -g $RG -n $FN --query id -o tsv)/functions/StartOnBlobCreated \
     --included-event-types Microsoft.Storage.BlobCreated \
     --subject-begins-with /blobServices/default/containers/uploads/ --subject-ends-with /source -o none && ok "subscription to-pipeline" ;;
status)
  say "StreamForge"
  echo "  Web:   $(out webUrl)"
  echo "  RTMP:  rtmp://$(out liveHost):1935/live   (stream key comes from the Go live page)"
  say "Transcoder runs"
  az containerapp job execution list -g $RG -n caj-sf-transcode --query "[].{name:name, status:properties.status, start:properties.startTime}" -o table || true ;;
testlive)
  KEY=${2:?usage: testlive '<stream key from the Go live page>'}
  say "Streaming a test pattern for 60 seconds"
  ffmpeg -hide_banner -loglevel warning -re -f lavfi -i testsrc2=size=1280x720:rate=30 -f lavfi -i sine=frequency=440 \
     -t 60 -c:v libx264 -preset veryfast -b:v 2500k -g 60 -c:a aac -b:a 128k -f flv "rtmp://$(out liveHost):1935/live/$KEY" ;;
delete)
  say "Deleting $RG and everything in it"
  az group delete -n $RG --yes && ok "gone"
  KV=$(az keyvault list-deleted --query "[?contains(name,'kv-sf-$SUF')].name" -o tsv)
  [ -n "$KV" ] && az keyvault purge -n $KV -o none && ok "purged soft-deleted vault $KV"
  rm -f .live.env ;;
*) sed -n '2,9p' "$0" ;;
esac
