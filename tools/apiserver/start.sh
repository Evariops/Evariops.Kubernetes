#!/usr/bin/env bash
# Starts a real API server for the contract tests, without kubelet, Docker or kind: etcd and kube-apiserver, and with
# --controller-manager the kube-controller-manager too (garbage collection, namespace deletion, service account tokens,
# CSR signing and approval). Everything lives in the work directory: certificates, data, logs, PID files, and the
# kubeconfig and env files that tests read.
#
#   tools/apiserver/start.sh v1.38.0 /tmp/k8s-1.38 [--controller-manager]
#
# Nothing here reads or writes ~/.kube: the kubeconfig is <workdir>/kubeconfig, and only it.
set -euo pipefail
# Numbers with a dot, whatever the machine's locale (printf refuses 1.5 under fr_FR).
export LC_ALL=C

here=$(cd "$(dirname "$0")" && pwd)
version=${1:?usage: start.sh <kubernetes version> <workdir> [--controller-manager]}
work=${2:?usage: start.sh <kubernetes version> <workdir> [--controller-manager]}
controller_manager=false
[ "${3:-}" = "--controller-manager" ] && controller_manager=true

bin=$("$here/fetch.sh" "$version")
mkdir -p "$work/logs" "$work/pki"
work=$(cd "$work" && pwd)
pki="$work/pki"
started=$(date +%s.%N)
# Whatever fails after this point, nothing started here keeps running.
trap '"$here/stop.sh" "$work" > /dev/null 2>&1 || true' ERR

# Out of the range the kernel hands to outgoing connections (32768 and up): one of them, or another server started at the
# same time, would take the port between this look and etcd's own.
free_port() {
  python3 -c '
import random, socket
while True:
    port = random.randint(20000, 32000)
    with socket.socket() as s:
        try:
            s.bind(("127.0.0.1", port))
        except OSError:
            continue
    print(port)
    break'
}

# A throwaway CA, the API server's serving certificate, and the service account key pair. ECDSA keys: fast to make.
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 2 \
  -subj "/CN=evariops-test-ca" -keyout "$pki/ca.key" -out "$pki/ca.crt" 2> /dev/null
openssl req -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -subj "/CN=kube-apiserver" \
  -addext "subjectAltName=IP:127.0.0.1,IP:::1,DNS:localhost,DNS:kubernetes.default.svc" \
  -keyout "$pki/apiserver.key" -out "$pki/apiserver.csr" 2> /dev/null
openssl x509 -req -in "$pki/apiserver.csr" -CA "$pki/ca.crt" -CAkey "$pki/ca.key" -CAcreateserial -days 2 \
  -copy_extensions copy -out "$pki/apiserver.crt" 2> /dev/null
# A client certificate in system:masters, for the kubeconfig context that authenticates with it.
openssl req -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -subj "/O=system:masters/CN=evariops-cert-admin" \
  -keyout "$pki/admin.key" -out "$pki/admin.csr" 2> /dev/null
openssl x509 -req -in "$pki/admin.csr" -CA "$pki/ca.crt" -CAkey "$pki/ca.key" -CAcreateserial -days 2 \
  -out "$pki/admin.crt" 2> /dev/null
openssl ecparam -name prime256v1 -genkey -noout -out "$pki/sa.key" 2> /dev/null
openssl ec -in "$pki/sa.key" -pubout -out "$pki/sa.pub" 2> /dev/null

# An admin token in system:masters: it passes RBAC, which stays on for the tests that check permissions.
token=$(openssl rand -hex 24)
echo "$token,evariops-admin,evariops-admin,system:masters" > "$pki/tokens.csv"

etcd_client=$(free_port)
etcd_peer=$(free_port)
port=$(free_port)

"$bin/etcd" --name default --data-dir "$work/etcd" \
  --listen-client-urls "http://127.0.0.1:$etcd_client" --advertise-client-urls "http://127.0.0.1:$etcd_client" \
  --listen-peer-urls "http://127.0.0.1:$etcd_peer" --initial-advertise-peer-urls "http://127.0.0.1:$etcd_peer" \
  --initial-cluster "default=http://127.0.0.1:$etcd_peer" --unsafe-no-fsync --log-level warn \
  > "$work/logs/etcd.log" 2>&1 &
echo $! > "$work/etcd.pid"

apiserver=(
  "$bin/kube-apiserver"
  --etcd-servers "http://127.0.0.1:$etcd_client"
  --bind-address 127.0.0.1 --advertise-address 127.0.0.1 --secure-port "$port"
  --endpoint-reconciler-type none
  --tls-cert-file "$pki/apiserver.crt" --tls-private-key-file "$pki/apiserver.key"
  --client-ca-file "$pki/ca.crt"
  --token-auth-file "$pki/tokens.csv"
  --authorization-mode RBAC
  --service-account-issuer https://kubernetes.default.svc.cluster.local
  --service-account-key-file "$pki/sa.pub" --service-account-signing-key-file "$pki/sa.key"
  --service-cluster-ip-range 10.0.0.0/24
  --allow-privileged=true
  --cert-dir "$work/pki/generated"
  --profiling=false
)
"${apiserver[@]}" > "$work/logs/kube-apiserver.log" 2>&1 &
echo $! > "$work/kube-apiserver.pid"
# The exact command, so that restart-apiserver.sh starts the same server again on the same etcd.
printf '%q ' "${apiserver[@]}" > "$work/kube-apiserver.cmd"

server="https://127.0.0.1:$port"
cat > "$work/kubeconfig" << KUBECONFIG
apiVersion: v1
kind: Config
clusters:
  - name: test
    cluster:
      server: $server
      certificate-authority-data: $(base64 -w0 "$pki/ca.crt")
  # The same server, with paths relative to this file rather than inline data.
  - name: test-files
    cluster:
      server: $server
      certificate-authority: pki/ca.crt
users:
  - name: admin
    user:
      token: $token
  - name: cert-admin
    user:
      client-certificate: pki/admin.crt
      client-key: pki/admin.key
contexts:
  - name: test
    context:
      cluster: test
      user: admin
  - name: test-cert
    context:
      cluster: test-files
      user: cert-admin
      namespace: kube-system
current-context: test
KUBECONFIG
cat > "$work/env" << ENV
KUBERNETES_SERVER=$server
KUBERNETES_TOKEN=$token
KUBERNETES_CA_FILE=$pki/ca.crt
KUBERNETES_VERSION=$version
KUBECONFIG=$work/kubeconfig
ENV

fail() {
  echo "$1; last lines of $2:" >&2
  tail -n 30 "$work/logs/$2" >&2
  "$here/stop.sh" "$work" > /dev/null 2>&1 || true
  exit 1
}

ready=false
for _ in $(seq 1 600); do
  if curl --silent --fail --cacert "$pki/ca.crt" -H "Authorization: Bearer $token" "$server/readyz" > /dev/null 2>&1; then
    ready=true
    break
  fi
  kill -0 "$(cat "$work/kube-apiserver.pid")" 2> /dev/null || fail "kube-apiserver exited" kube-apiserver.log
  kill -0 "$(cat "$work/etcd.pid")" 2> /dev/null || fail "etcd exited" etcd.log
  sleep 0.1
done
$ready || fail "kube-apiserver is not ready after 60 s" kube-apiserver.log

if $controller_manager; then
  "$bin/kube-controller-manager" \
    --kubeconfig "$work/kubeconfig" \
    --authentication-skip-lookup=true --authorization-always-allow-paths /healthz \
    --bind-address 127.0.0.1 --secure-port "$(free_port)" \
    --leader-elect=false --use-service-account-credentials=false \
    --service-account-private-key-file "$pki/sa.key" --root-ca-file "$pki/ca.crt" \
    --cluster-signing-cert-file "$pki/ca.crt" --cluster-signing-key-file "$pki/ca.key" \
    --controllers garbage-collector-controller,namespace-controller,serviceaccount-controller,serviceaccount-token-controller,certificatesigningrequest-signing-controller,certificatesigningrequest-approving-controller,certificatesigningrequest-cleaner-controller,root-ca-certificate-publisher-controller \
    > "$work/logs/kube-controller-manager.log" 2>&1 &
  echo $! > "$work/kube-controller-manager.pid"
  # The controller manager is up once it published the root CA into the default namespace.
  published=false
  for _ in $(seq 1 300); do
    kill -0 "$(cat "$work/kube-controller-manager.pid")" 2> /dev/null || fail "kube-controller-manager exited" kube-controller-manager.log
    if curl --silent --fail --cacert "$pki/ca.crt" -H "Authorization: Bearer $token" \
      "$server/api/v1/namespaces/default/configmaps/kube-root-ca.crt" > /dev/null 2>&1; then
      published=true
      break
    fi
    sleep 0.1
  done
  $published || fail "kube-controller-manager did not start its controllers in 30 s" kube-controller-manager.log
fi

elapsed=$(awk -v s="$started" -v e="$(date +%s.%N)" 'BEGIN { print e - s }')
printf 'Kubernetes %s ready at %s in %.1f s (work directory %s)\n' "$version" "$server" "$elapsed" "$work"
