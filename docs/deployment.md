# Keydral Deployment Guide

## Production Deployment

This guide covers deploying Keydral to production environments with security hardening, high availability, and operational best practices.

## Deployment Architecture

Keydral follows a cloud-native architecture:

```
Internet/Load Balancer
        ↓
   [API Gateway]
        ↓
   [Keydral API] (multiple replicas)
        ↓
   [PostgreSQL] (managed service or HA cluster)
        ↓
   [Keycloak] (external OIDC provider)
```

---

## Pre-Deployment Checklist

- [ ] PostgreSQL 14+ production database
- [ ] Keycloak 23+ configured with HTTPS
- [ ] TLS certificates for API domain
- [ ] Load balancer configured
- [ ] Backup and recovery plan
- [ ] Monitoring and alerting setup
- [ ] Security group rules configured
- [ ] API key rotation schedule
- [ ] Audit log retention policy
- [ ] Disaster recovery runbook

---

## Deployment Options

### Option 1: Kubernetes (Recommended)

Production-grade deployment with high availability and autoscaling.

#### Prerequisites

- Kubernetes cluster (v1.24+)
- kubectl configured
- An ingress controller, for access from outside the cluster
- Container registry (Docker Hub, ECR, ACR, etc.)

#### Step 1: Build & Push Docker Image

```bash
# Build image
docker build -t myregistry/keydral-api:1.0.0 .

# Push to registry
docker push myregistry/keydral-api:1.0.0
```

#### Step 2: Write the Manifests

Create `keydral.yaml`. Step 5 applies it, after the database and the secrets have been created:

```yaml
apiVersion: apps/v1
kind: Deployment
metadata:
  name: keydral
  namespace: keydral
  labels:
    app: keydral
spec:
  replicas: 3 # with an autoscaler, remove this line before the first "kubectl apply"
  selector:
    matchLabels:
      app: keydral
  template:
    metadata:
      labels:
        app: keydral
    spec:
      automountServiceAccountToken: false
      securityContext:
        runAsNonRoot: true
        runAsUser: 1000
        fsGroup: 1000
      topologySpreadConstraints:
        - maxSkew: 1
          topologyKey: kubernetes.io/hostname
          whenUnsatisfiable: ScheduleAnyway
          labelSelector:
            matchLabels:
              app: keydral
      containers:
        - name: keydral
          image: myregistry/keydral-api:1.0.0 # always the version that migrate last ran with
          ports:
            - name: http
              containerPort: 5001
          env:
            - name: ASPNETCORE_ENVIRONMENT
              value: Production
            - name: ASPNETCORE_HTTP_PORTS # the ingress handles HTTPS
              value: "5001"
            - name: Keycloak__Url
              value: https://keycloak.example.com
            - name: Keycloak__Realm
              value: keydral
            - name: Encryption__MasterKeyFilePath
              value: /etc/keydral-keys/masterkey
          envFrom:
            - secretRef:
                name: keydral-api # Database__ConnectionString, see step 5
          livenessProbe:
            httpGet:
              path: /alive
              port: http
            initialDelaySeconds: 10
            periodSeconds: 10
          readinessProbe:
            httpGet:
              path: /health
              port: http
            initialDelaySeconds: 5
            periodSeconds: 5
          resources:
            requests:
              cpu: 250m
              memory: 256Mi
            limits:
              cpu: 500m
              memory: 512Mi
          securityContext:
            allowPrivilegeEscalation: false
            readOnlyRootFilesystem: true
            capabilities:
              drop: ["ALL"]
          volumeMounts:
            - name: keys
              mountPath: /etc/keydral-keys
              readOnly: true
            - name: db-ca # the certificate authorities of the database server, see step 3
              mountPath: /etc/keydral-db-ca
              readOnly: true
            - name: logs
              mountPath: /app/logs
      volumes:
        - name: keys
          secret:
            secretName: keydral-keys
            defaultMode: 0440
        - name: db-ca
          configMap:
            name: keydral-db-ca # see step 4
        - name: logs
          emptyDir: {}
---
apiVersion: v1
kind: Service
metadata:
  name: keydral
  namespace: keydral
spec:
  selector:
    app: keydral
  ports:
    - name: http
      port: 80
      targetPort: http
---
apiVersion: networking.k8s.io/v1
kind: Ingress
metadata:
  name: keydral
  namespace: keydral
spec:
  ingressClassName: nginx # the class of your ingress controller
  tls:
    - secretName: keydral-tls
      hosts:
        - keydral.example.com
  rules:
    - host: keydral.example.com
      http:
        paths:
          - path: /
            pathType: Prefix
            backend:
              service:
                name: keydral
                port:
                  name: http
```

**Client addresses behind the ingress:** the API sees the ingress controller as the sender of every request. List the controller's own addresses as trusted proxies, or all clients share one per-IP rate limit and the audit log shows the ingress as the source address. Add them to `env` in `keydral.yaml`:

```yaml
            - name: ReverseProxy__TrustedProxies__0
              value: "10.244.3.17" # ingress controller address
            - name: ReverseProxy__TrustedProxies__1
              value: "10.244.5.0/28" # or a network used only by the ingress controller
```

List only the ingress controller's addresses, not the whole pod or node network. Any machine in a listed network can choose the client address that the API sees. If pod addresses change, run the controller on a dedicated address range. See [Trusted proxies](api/README.md#trusted-proxies).

#### Step 3: Configure PostgreSQL

Use managed database services:

**AWS RDS:**

```bash
# The minor version of PostgreSQL 17 that is the default in your region
ENGINE_VERSION=$(aws rds describe-db-engine-versions \
  --engine postgres \
  --engine-version 17 \
  --default-only \
  --query 'DBEngineVersions[0].EngineVersion' \
  --output text)

# Create RDS instance. AWS creates the administrator's password and stores it in Secrets Manager
aws rds create-db-instance \
  --db-instance-identifier keydral-prod \
  --db-instance-class db.t3.medium \
  --engine postgres \
  --engine-version "$ENGINE_VERSION" \
  --allocated-storage 100 \
  --storage-type gp3 \
  --storage-encrypted \
  --master-username keydral_admin \
  --manage-master-user-password \
  --db-subnet-group-name "<subnet group>" \
  --vpc-security-group-ids "<security group ID>" \
  --no-publicly-accessible

# Wait until it is ready, and show its address and the ARN of the secret with the password
aws rds wait db-instance-available --db-instance-identifier keydral-prod
aws rds describe-db-instances \
  --db-instance-identifier keydral-prod \
  --query 'DBInstances[0].[Endpoint.Address,MasterUserSecret.SecretArn]' \
  --output text

# Show the administrator's user name and password
aws secretsmanager get-secret-value --secret-id "<secret ARN>" --query SecretString --output text

# Download the certificates of the RDS certificate authorities
curl --fail --show-error -o global-bundle.pem https://truststore.pki.rds.amazonaws.com/global/global-bundle.pem
```

The security group must allow the cluster and the machine where you run step 4 to connect to port 5432. In step 4, `<administrator>` is `keydral_admin`. RDS changes its password every seven days by default, so read it from Secrets Manager each time.

RDS server certificates are issued by Amazon's own [certificate authorities](https://docs.aws.amazon.com/AmazonRDS/latest/UserGuide/UsingWithRDS.SSL.html), which neither the image nor most operating systems trust. The commands and connection strings in this guide therefore check the server against `global-bundle.pem`. Keep the file: `psql` and the backup commands need it too. Replace `postgres.example.com` with the address that RDS shows, not with a DNS name of your own, because the certificate must match the host name.

**Azure Database for PostgreSQL:**

```bash
# Create PostgreSQL Flexible Server
az postgres flexible-server create \
  --name keydral-prod \
  --resource-group keydral-rg \
  --sku-name Standard_B2s \
  --tier Burstable \
  --version 15
```

The [certificate authorities that Azure uses](https://learn.microsoft.com/en-us/azure/postgresql/security/security-tls) are public, and the image already trusts them. Change these parts of the guide:

- Don't create the ConfigMap `keydral-db-ca` in step 4, and remove the volume `db-ca` and its mount from `keydral.yaml` and `keydral-migrate.yaml`.
- Leave out `Root Certificate` in the connection strings, but keep `SSL Mode=VerifyFull`.
- In the commands, use `sslrootcert=system` and `PGSSLROOTCERT=system` instead of the file. This needs version 16 or later of `psql` and the other PostgreSQL client tools.

**A server with a certificate from your own certificate authority:** use the certificate of that authority as `global-bundle.pem`.

#### Step 4: Create the Tables

The API doesn't change the database schema outside Development. The same image does that as a separate step, with the command `migrate`. Two database users keep the API from changing the schema:

| User | Used by | Permissions |
|---|---|---|
| `keydral_user` | `migrate` | Owns the database |
| `keydral_api` | The API | Reads and changes data. `migrate` sets the permissions for each table |

1. Create both users and the database as the administrator of the server. [create-api-user.sql](../scripts/create-api-user.sql) creates the API's user. `keydral_user` must own the database:

   ```bash
   # \password asks for the password. The GRANT is needed when the administrator isn't a superuser
   psql "host=postgres.example.com user=<administrator> dbname=postgres sslmode=verify-full sslrootcert=global-bundle.pem" \
     -c "CREATE ROLE keydral_user LOGIN" -c "\password keydral_user" -c "GRANT keydral_user TO CURRENT_USER"
   psql "host=postgres.example.com user=<administrator> dbname=postgres sslmode=verify-full sslrootcert=global-bundle.pem" \
     -c "CREATE DATABASE keydral_prod OWNER keydral_user"

   read -rs API_DATABASE_PASSWORD && export API_DATABASE_PASSWORD
   psql "host=postgres.example.com user=<administrator> dbname=keydral_prod sslmode=verify-full sslrootcert=global-bundle.pem" \
     -f scripts/create-api-user.sql
   ```

2. Store the connection string of `keydral_user` in a secret that only the migration uses. `migrate.env` has one line: `Database__ConnectionString=Host=postgres.example.com;Database=keydral_prod;Username=keydral_user;Password=...;SSL Mode=VerifyFull;Root Certificate=/etc/keydral-db-ca/global-bundle.pem`. Connect to PostgreSQL directly, not through a pooler such as PgBouncer. The ConfigMap `keydral-db-ca` holds the certificates from step 3, for `migrate` and the API.

   ```bash
   kubectl create namespace keydral
   kubectl create secret generic keydral-migrate -n keydral --from-env-file=migrate.env
   rm migrate.env

   kubectl create configmap keydral-db-ca -n keydral --from-file=global-bundle.pem
   ```

3. Create `keydral-migrate.yaml`:

   ```yaml
   apiVersion: batch/v1
   kind: Job
   metadata:
     name: keydral-migrate-1-0-0 # a new name for each version
     namespace: keydral
   spec:
     backoffLimit: 0
     template:
       spec:
         restartPolicy: Never
         securityContext:
           runAsNonRoot: true
           runAsUser: 1000
         containers:
           - name: migrate
             image: myregistry/keydral-api:1.0.0 # the version that you are about to deploy
             args: ["migrate"]
             env:
               - name: Database__ApiUser
                 value: keydral_api
             envFrom:
               - secretRef:
                   name: keydral-migrate
             securityContext:
               allowPrivilegeEscalation: false
               readOnlyRootFilesystem: true
               capabilities:
                 drop: ["ALL"]
             volumeMounts:
               - name: db-ca
                 mountPath: /etc/keydral-db-ca
                 readOnly: true
         volumes:
           - name: db-ca
             configMap:
               name: keydral-db-ca
   ```

4. Run it, and continue only when it has completed:

   ```bash
   kubectl apply -f keydral-migrate.yaml
   kubectl wait --for=condition=complete --timeout=15m -n keydral job/keydral-migrate-1-0-0
   kubectl logs -n keydral job/keydral-migrate-1-0-0
   ```

   The last line of the log is `The database is up to date`. If `kubectl wait` times out, the migration has failed or is still running. The log says which.

#### Step 5: Deploy

1. Store the connection string of `keydral_api` in a secret. `api.env` has one line: `Database__ConnectionString=Host=postgres.example.com;Database=keydral_prod;Username=keydral_api;Password=...;SSL Mode=VerifyFull;Root Certificate=/etc/keydral-db-ca/global-bundle.pem`.

   ```bash
   kubectl create secret generic keydral-api -n keydral --from-env-file=api.env
   rm api.env
   ```

2. Create the secret `keydral-keys` with the master key: see [Master Key Protection](#master-key-protection). `keydral.yaml` already mounts it.
3. Create the certificate `keydral-tls`: see [TLS/HTTPS](#tlshttps).
4. Deploy, and wait until all pods are ready:

   ```bash
   kubectl apply -f keydral.yaml
   kubectl rollout status deployment/keydral -n keydral --timeout=5m
   kubectl get pods,svc,ingress -n keydral
   ```

5. The health checks test neither the database nor the master key, so pods can be ready when the API can't use them. Create the [first user and policy](SETUP.md#first-user-roles-and-policies), and then store and read a test secret. If that fails, look for the reason in the log:

   ```bash
   kubectl logs -n keydral -l app=keydral --tail=-1 | grep -iE "connection to database|SSL handshake|master key"
   ```

---

### Option 2: Docker Compose (Small Scale)

For single-server deployments or staging environments.

#### Prerequisites

- Docker 20.0+
- Docker Compose 2.0+
- Linux server (Ubuntu 20.04+ recommended)

#### Step 1: Prepare Server

```bash
# Update system
sudo apt-get update && sudo apt-get upgrade -y

# Install Docker
curl https://get.docker.com | sh
sudo usermod -aG docker $USER

# Install Docker Compose
sudo curl -L \
  "https://github.com/docker/compose/releases/download/v2.20.0/docker-compose-$(uname -s)-$(uname -m)" \
  -o /usr/local/bin/docker-compose
sudo chmod +x /usr/local/bin/docker-compose
```

#### Step 2: Configure Production Compose File

Create `docker-compose.prod.yml`:

```yaml
version: "3.9"

services:
  api:
    image: myregistry/keydral-api:1.0.0
    user: "1654:1654" # the user "app" in the image. It must be able to read keys/ and the certificate
    ports:
      - "5001:5001"
    environment:
      ASPNETCORE_ENVIRONMENT: Production
      ASPNETCORE_URLS: https://+:5001
      ASPNETCORE_Kestrel__Certificates__Default__Path: /app/certs/keydral.crt
      ASPNETCORE_Kestrel__Certificates__Default__KeyPath: /app/certs/keydral.key
      Keycloak__Url: https://keycloak.example.com
      Keycloak__Realm: keydral
      Database__ConnectionString: Host=postgres;Database=keydral_prod;Username=keydral_api;Password=${API_DATABASE_PASSWORD}
      Encryption__MasterKeyFilePath: /etc/keydral-keys/masterkey
    volumes:
      - ./certs:/app/certs:ro
      - ./keys:/etc/keydral-keys:ro
      - ./logs:/app/logs
    depends_on:
      migrate:
        condition: service_completed_successfully
    restart: unless-stopped
    healthcheck:
      # The image has wget but not curl. The certificate is for the public name, not for localhost
      test: ["CMD", "wget", "-q", "-O", "/dev/null", "--no-check-certificate", "https://localhost:5001/health"]
      interval: 30s
      timeout: 10s
      retries: 3

  # Creates or upgrades the tables and exits. The API starts only if this succeeds.
  migrate:
    image: myregistry/keydral-api:1.0.0 # always the same version as api
    command: ["migrate"]
    environment:
      Database__ConnectionString: Host=postgres;Database=keydral_prod;Username=keydral_user;Password=${DATABASE_PASSWORD}
      Database__ApiUser: keydral_api
    depends_on:
      postgres:
        condition: service_healthy
    restart: "no"

  postgres:
    image: postgres:15-alpine
    environment:
      POSTGRES_DB: keydral_prod
      POSTGRES_USER: keydral_user
      POSTGRES_PASSWORD: ${DATABASE_PASSWORD}
      API_DATABASE_PASSWORD: ${API_DATABASE_PASSWORD}
    volumes:
      - postgres-data:/var/lib/postgresql/data
      # Creates the API's database user when the volume is new
      - ./scripts/create-api-user.sql:/docker-entrypoint-initdb.d/create-api-user.sql:ro
    restart: unless-stopped
    healthcheck:
      # With -h, the server isn't reported as ready while it is still being set up
      test: ["CMD-SHELL", "pg_isready -U keydral_user -h localhost"]
      interval: 10s
      timeout: 5s
      retries: 5

volumes:
  postgres-data:
```

#### Step 3: Deploy

Copy [create-api-user.sql](../scripts/create-api-user.sql) to `scripts/` next to the Compose file, create the certificate in `certs/` (see [TLS/HTTPS](#tlshttps)), and create the master key in `keys/` (see [Master Key Protection](#master-key-protection)).

```bash
# Create .env file with secrets. Only you can read it
(umask 077; cat > .env) << EOF
DATABASE_PASSWORD=$(openssl rand -hex 32)
API_DATABASE_PASSWORD=$(openssl rand -hex 32)
EOF
chmod 600 .env # if the file already existed

# The API writes its log files here
mkdir -p logs
sudo chown -R 1654:1654 logs

# Start services
docker-compose -f docker-compose.prod.yml up -d

# Verify
docker-compose -f docker-compose.prod.yml ps
docker-compose -f docker-compose.prod.yml logs migrate
```

The last line from `migrate` is `The database is up to date`. If it fails, `up` reports that the service didn't complete successfully, and the API doesn't start.

The health check doesn't test the master key. Create the [first user and policy](SETUP.md#first-user-roles-and-policies), and then store and read a test secret. If storing it returns `400` with `Failed to create secret`, or reading it returns `500`, look for the reason with `docker-compose -f docker-compose.prod.yml logs api | grep -i "master key"`.

---

## Security Configuration

### Keycloak Realm

- Import [keydral-realm.json](../src/Keydral.AppHost/realm/keydral-realm.json) as a new realm. It has no users: see [First User, Roles and Policies](SETUP.md#first-user-roles-and-policies).
- An import does not change a realm that already exists. When you upgrade Keydral, follow [Update an Existing Realm](SETUP.md#update-an-existing-realm).
- Set `Keycloak:Url` to the public HTTPS address of Keycloak, without a slash at the end. The API accepts only tokens whose issuer is `<Keycloak:Url>/realms/<Keycloak:Realm>` or the issuer that Keycloak reports at that address. Outside Development, the API requires HTTPS for it.
- Set `keycloak_url` in the CLI configuration to the same address.
- Keycloak must sign access tokens with an RSA or ECDSA algorithm (its default is `RS256`). EdDSA is not supported.

### TLS/HTTPS

**Kubernetes with cert-manager:**

```yaml
apiVersion: cert-manager.io/v1
kind: Certificate
metadata:
  name: keydral-tls
  namespace: keydral
spec:
  secretName: keydral-tls
  commonName: keydral.example.com
  dnsNames:
    - keydral.example.com
  issuerRef:
    name: letsencrypt-prod
    kind: ClusterIssuer
```

**Docker Compose:**

```bash
# Generate self-signed cert (or use Let's Encrypt)
mkdir -p certs
sudo openssl req -x509 -nodes -days 365 -newkey rsa:2048 \
  -subj "/CN=keydral.example.com" \
  -addext "subjectAltName=DNS:keydral.example.com" \
  -keyout certs/keydral.key \
  -out certs/keydral.crt

# Only the API's user can read the private key
sudo chown 1654:1654 certs/keydral.key
sudo chmod 600 certs/keydral.key
```

When you replace the certificate, also one from Let's Encrypt, set the owner and permissions of the new key in the same way. Then restart the API with `docker-compose -f docker-compose.prod.yml restart api`.

### Master Key Protection

Without the master key, the secrets in the database can't be read, and nothing can recover them. Back up the key when you create it, before you store the first secret. Keep that copy **separate from the database backups**, for example in a password manager: anyone who has both can read all secrets. See also [Master Key](SETUP.md#master-key).

If you already have a master key, use it instead of creating a new one.

**Kubernetes:**

```bash
# Create the key. Only you can read the file
(umask 077; set -o noclobber; openssl rand -base64 32 > masterkey.txt)

# Create the secret that keydral.yaml mounts
kubectl create secret generic keydral-keys \
  -n keydral \
  --from-file=masterkey=./masterkey.txt
```

Back up `masterkey.txt`, and then delete it.

**Docker Compose:**

The API runs as user 1654, the user `app` in the .NET images. Only that user can read the key file. If your Compose file is from an earlier version of this guide, also change the owner of `certs/keydral.key` (see [TLS/HTTPS](#tlshttps)) and of `logs` (see [step 3](#step-3-deploy)) before you start the API with the new file.

Run this in the directory of the Compose file:

```bash
# Create the key. An existing key is never overwritten
sudo install -d -m 700 -o 1654 -g 1654 keys
sudo sh -c 'umask 077; set -C; openssl rand -base64 32 > keys/masterkey && chown 1654:1654 keys/masterkey'

# Show the key, to back it up
sudo cat keys/masterkey
```

To use an existing key instead, for example on a new server, replace the second command with this one, which doesn't overwrite a key either:

```bash
if sudo test -e keys/masterkey; then echo "keys/masterkey already exists. Nothing was changed"
else sudo install -m 600 -o 1654 -g 1654 <key file> keys/masterkey; fi
```

Then delete `<key file>` from the server, when you have a backup of it elsewhere.

If `keys/masterkey` is the wrong key, for example a new one on a server where you restore a backup, first back it up and move it away with `sudo mv keys/masterkey keys/masterkey.old`. Secrets that were stored with it can't be read with the other key. The API loads the key after `docker-compose -f docker-compose.prod.yml restart api`.

### Network Security

**Kubernetes Network Policy:**

```yaml
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata:
  name: keydral-netpol
  namespace: keydral
spec:
  podSelector:
    matchLabels:
      app: keydral
  policyTypes:
    - Ingress
  ingress:
    - from:
        - namespaceSelector:
            matchLabels:
              kubernetes.io/metadata.name: ingress-nginx # the namespace of your ingress controller
      ports:
        - protocol: TCP
          port: 5001 # the port of the pods, not of the service
```

**Database Security:**

```bash
# Restrict database access to application only
# In AWS Security Group:
# - Allow port 5432 only from application security group

# Enable SSL for database connection
# In connection string:
# Host=postgres.example.com;SSL Mode=VerifyFull;Root Certificate=/etc/keydral-db-ca/global-bundle.pem
```

---

## Database Administration

### Backup Strategy

**Automated Daily Backups:**

For a server outside Docker Compose, the script needs the certificates from [step 3](#step-3-configure-postgresql) of the installation. Copy them to a fixed place first: `sudo install -D -m 644 global-bundle.pem /etc/keydral/global-bundle.pem`.

```bash
#!/bin/bash
# backup.sh - Run via cron daily. pg_dump reads the password of keydral_user from ~/.pgpass
# If a step fails, the script stops, so that no older backups are deleted
set -euo pipefail
umask 077 # only the user that runs the script can read the backups

PGHOST=postgres.example.com
PGUSER=keydral_user
PGDATABASE=keydral_prod
export PGSSLMODE=verify-full PGSSLROOTCERT=/etc/keydral/global-bundle.pem
BACKUP_DIR=/backups/keydral
DATE=$(date +%Y%m%d_%H%M%S)

BACKUP=$BACKUP_DIR/keydral_$DATE.dump

mkdir -p "$BACKUP_DIR"

# Back up, and read the whole file to check it
pg_dump -h "$PGHOST" -U "$PGUSER" -Fc "$PGDATABASE" > "$BACKUP"
pg_restore -f /dev/null "$BACKUP"

# Keep only last 30 days
find "$BACKUP_DIR" -name "keydral_*.dump" -mtime +30 -delete

# Upload to S3
aws s3 cp "$BACKUP" s3://keydral-backups/
```

With Docker Compose, the database can't be reached from outside. Replace the two database commands in the script:

```bash
cd /opt/keydral # the directory of the Compose file
export PATH="$PATH:/usr/local/bin" # cron doesn't look for docker-compose there
docker-compose -f docker-compose.prod.yml exec -T postgres \
  pg_dump -U keydral_user -Fc keydral_prod > "$BACKUP"
docker-compose -f docker-compose.prod.yml exec -T postgres \
  pg_restore -f /dev/null < "$BACKUP"
```

The `umask` in the script applies only to new folders and files. If the backup folder already existed, restrict it and the files in it to their owner once:

```bash
chmod 700 /backups/keydral
find /backups/keydral -type f -exec chmod 600 {} +
```

Backups from earlier upgrades are in the directory where you ran the upgrade. With Docker Compose, other users must be able to read some files there, so restrict only the backups: `chmod 600 keydral-*.dump`.

The database backup doesn't contain the master key. [Back up the key](#master-key-protection) separately, not in the same place.

To restore a backup, see [Recovery Procedures](#recovery-procedures).

**AWS RDS Automated Backups:**

```bash
# Changes the existing server. Backups can't be turned on without a short outage, if they were off (0 days):
# that change waits for the maintenance window, unless you add --apply-immediately
aws rds modify-db-instance \
  --db-instance-identifier keydral-prod \
  --backup-retention-period 30 \
  --cloudwatch-logs-export-configuration '{"EnableLogTypes":["postgresql"]}'
```

---

## Scaling Considerations

### Horizontal Scaling

Keydral API is stateless and can scale horizontally. The autoscaler and `replicas` in `keydral.yaml` must not be used together. If you have already applied the file with `replicas`, first remove the line with `kubectl apply edit-last-applied deployment/keydral -n keydral`, and then from the file. Otherwise the next `kubectl apply` scales the API down to one pod.

```bash
# Kubernetes HPA
kubectl autoscale deployment keydral \
  --min=3 --max=10 \
  --cpu-percent=70 \
  -n keydral

# Monitor scaling
kubectl get hpa keydral -n keydral -w
```

### Database Scaling

PostgreSQL performance optimization:

```sql
-- Monitor slow queries, as an administrator. The server must have pg_stat_statements in shared_preload_libraries
CREATE EXTENSION IF NOT EXISTS pg_stat_statements;

SELECT query, calls, mean_exec_time
FROM pg_stat_statements
ORDER BY mean_exec_time DESC
LIMIT 10;
```

For indexes, see [Query Optimization](#query-optimization).

---

## Maintenance

### Zero-Downtime Deployments

Only for versions without new database migrations. For other versions, follow [Database Migrations](#database-migrations). Set the new version in `keydral.yaml` too, or the next `kubectl apply` brings the old version back.

```bash
# Kubernetes rolling update
kubectl set image deployment/keydral \
  keydral=myregistry/keydral-api:1.1.0 \
  -n keydral

# Monitor rollout
kubectl rollout status deployment/keydral -n keydral

# Rollback if needed
kubectl rollout undo deployment/keydral -n keydral
```

### Database Migrations

A new version can need changes to the database. The command `migrate` in the new image makes them. It exits with code 1 and an error that starts with `The migration failed` if something goes wrong. The API doesn't check the database when it starts, so never start a new version after a failed migration.

Read the `Upgrading` sections below first. Then stop the API, back up, migrate, and start the new version. Changes made after the backup would be lost if you have to restore it, which is why the API is stopped first.

**Docker Compose:** set the new version for both `api` and `migrate` in `docker-compose.prod.yml`. If you also take over other changes from the Compose file above, first create the master key and change the owners of the files that the API uses: see [Master Key Protection](#master-key-protection).

```bash
# Back up, read the whole file to check it, run migrate, and start the API. Each step needs the one before it
BACKUP=keydral-$(date +%Y%m%d-%H%M%S).dump
docker-compose -f docker-compose.prod.yml pull api migrate \
  && docker-compose -f docker-compose.prod.yml stop api \
  && (umask 077; docker-compose -f docker-compose.prod.yml exec -T postgres \
    pg_dump -U keydral_user -Fc keydral_prod > "$BACKUP") \
  && docker-compose -f docker-compose.prod.yml exec -T postgres \
    pg_restore -f /dev/null < "$BACKUP" \
  && docker-compose -f docker-compose.prod.yml up -d

docker-compose -f docker-compose.prod.yml logs migrate
```

**Kubernetes:** set the new version in `keydral-migrate.yaml`, in the image and in the name of the Job. Set it in `keydral.yaml` too, or the next `kubectl apply` brings the old version back.

```bash
# Continue when all pods are gone: they finish their requests first
kubectl scale deployment/keydral --replicas=0 -n keydral
kubectl wait --for=delete pod -l app=keydral -n keydral --timeout=2m

# Back up, read the whole file to check it, migrate, and deploy. Each step needs the one before it
export PGSSLMODE=verify-full PGSSLROOTCERT=global-bundle.pem # the file from step 3 of the installation
BACKUP=keydral-$(date +%Y%m%d-%H%M%S).dump
(umask 077; pg_dump -h postgres.example.com -U keydral_user -Fc keydral_prod > "$BACKUP") \
  && pg_restore -f /dev/null "$BACKUP" \
  && kubectl apply -f keydral-migrate.yaml \
  && kubectl wait --for=condition=complete --timeout=15m -n keydral job/keydral-migrate-1-1-0 \
  && kubectl set image deployment/keydral keydral=myregistry/keydral-api:1.1.0 -n keydral \
  && kubectl scale deployment/keydral --replicas=3 -n keydral
```

**If a migration fails,** its own changes are undone, but migrations that completed before it stay. Correct the cause and run `migrate` again: it continues where it stopped. Keep the backup from before the first attempt. With Docker Compose, repeat only `docker-compose -f docker-compose.prod.yml up -d`. On Kubernetes, first delete the failed Job with `kubectl delete job keydral-migrate-1-1-0 -n keydral`, because a Job runs only once. To return to the earlier version instead, restore the backup before you start it. Keep the API stopped while you do that:

```bash
# Deletes the current database. With Docker Compose, run the commands with "exec -T postgres", without -h,
# and use keydral_user as the administrator
export PGSSLMODE=verify-full PGSSLROOTCERT=global-bundle.pem # the file from step 3 of the installation
dropdb -h postgres.example.com -U <administrator> --force keydral_prod
createdb -h postgres.example.com -U <administrator> -O keydral_user keydral_prod
pg_restore -h postgres.example.com -U <administrator> -d keydral_prod --exit-on-error < <backup file>
```

**Overlapping runs** wait for each other, so a second run does no harm. It logs `Waiting for another run to finish`.

**Permissions:** every run gives the user in `Database__ApiUser` the permissions it needs on each table, also on new ones, and removes others that it was given on them. The user can only read and add entries in `"AuditLogs"`, `"EncryptionKeys"` and `"SecretVersions"`, and can't delete rows in any table. It has no access to the migration history. Use another user to archive audit entries.

**From one database user to two:** `keydral_user` must own the database and its tables. If another user owns the database, run `ALTER DATABASE keydral_prod OWNER TO keydral_user` as an administrator first. If the API still uses `keydral_user`, create `keydral_api` once, as part of the upgrade and before you run `migrate`. On Kubernetes, follow step 4 of the installation, but don't create `keydral_user` or the database. Before you start the API again, change its `Database__ConnectionString` to `keydral_api`, or it keeps using `keydral_user`. With Docker Compose, add `API_DATABASE_PASSWORD` to `.env`, make sure that only you can read that file (`chmod 600 .env`), update the Compose file as shown above, follow [Master Key Protection](#master-key-protection), and run:

```bash
docker-compose -f docker-compose.prod.yml up -d --wait postgres
docker-compose -f docker-compose.prod.yml exec postgres \
  psql -U keydral_user -d keydral_prod -f /docker-entrypoint-initdb.d/create-api-user.sql
```

### Database Certificate Authorities

Before the database server gets a certificate from an authority that `global-bundle.pem` doesn't contain, update the file. For RDS, download it again as in [step 3](#step-3-configure-postgresql). For your own certificate authority, add the new certificate to the file, and keep the old one until the server has changed. Replace the copy for the backups too, and then update the ConfigMap and restart the API:

```bash
kubectl create configmap keydral-db-ca -n keydral --from-file=global-bundle.pem --dry-run=client -o yaml \
  | kubectl replace -f - \
  && kubectl rollout restart deployment/keydral -n keydral
```

### Upgrading: Database Certificate Authorities

For Kubernetes with manifests from an earlier version of this guide. The client commands in this guide now need `global-bundle.pem`, and `migrate` and the API read it from a ConfigMap. For Azure, see [step 3](#step-3-configure-postgresql) instead: nothing has to be mounted. Make this change on its own, **before** you upgrade to a new version:

1. Get `global-bundle.pem` as in [step 3](#step-3-configure-postgresql) of the installation. Copy it to `/etc/keydral` and add the `export` line to your backup script: see [Backup Strategy](#backup-strategy).
2. Add the volume `db-ca` and its mount to `keydral.yaml` and `keydral-migrate.yaml`. In `secretRef`, change the names of the secrets to `keydral-api-2` and `keydral-migrate-2`. Keep the image version that is running now.
3. Write `migrate.env` and `api.env` again as in [step 4](#step-4-create-the-tables) and [step 5](#step-5-deploy), with the same passwords and with `Root Certificate`.
4. Create the ConfigMap and the new secrets, and start the API with them. You can run this again if a step fails:

   ```bash
   kubectl create configmap keydral-db-ca -n keydral --from-file=global-bundle.pem --dry-run=client -o yaml \
       | kubectl apply --server-side -f - \
     && kubectl create secret generic keydral-migrate-2 -n keydral --from-env-file=migrate.env --dry-run=client -o yaml \
       | kubectl apply --server-side -f - \
     && kubectl create secret generic keydral-api-2 -n keydral --from-env-file=api.env --dry-run=client -o yaml \
       | kubectl apply --server-side -f - \
     && kubectl apply -f keydral.yaml \
     && kubectl rollout status deployment/keydral -n keydral --timeout=5m
   ```

5. Store and read a test secret, as in [step 5](#step-5-deploy). If that fails, go back with `kubectl rollout undo deployment/keydral -n keydral`. The old secrets haven't changed.
6. When it works, delete the files and the old secrets:

   ```bash
   rm migrate.env api.env
   kubectl delete secret keydral-api keydral-migrate -n keydral
   ```

### Upgrading: Policy Evaluation

Policies now follow the [policy rules](api/README.md#policy-rules) for every secret operation. Review the stored policies **before** you upgrade, because two groups of policies change behavior:

- **Policies for `user:`, `group:` and `role:` start to apply.** Earlier versions stored them without using them. This includes **Allow** policies, which can give users access they did not have. `user:` takes a user ID, so `user:<username>` still matches nobody.
- **Policies with values that are no longer accepted** are handled so that they never give more access:

| Stored value | Effect of the policy |
|---|---|
| Effect other than `Allow` or `Deny` (also `allow` and `deny`) | The policy is a Deny, also in the rows below |
| Unsupported principal | An Allow grants nothing. A Deny applies to **everyone**, because its target is unknown |
| Empty action list, or an unknown action in it | An Allow grants only the known actions in the list. A Deny covers **every** action |
| Empty resource pattern | An Allow grants nothing. A Deny covers **every** secret |
| Other resource pattern that is no longer accepted | Used as it is. Patterns such as `/team-a/*` still match no secret |
| Whitespace around the principal or resource pattern | An Allow with such a principal grants nothing, and such a pattern is used as it is. A Deny ignores the whitespace |
| Empty name, or control characters in the name | No effect on access |

A matching Deny always wins over an Allow. Check overlapping policies too: some users can lose access they had.

List the policies that start to apply:

```sql
SELECT "Id", "Name", "Principal", "ResourcePattern", "Effect", "Actions"
FROM "Policies"
WHERE "IsEnabled" AND NOT "IsDeleted"
  AND "Principal" ~ '^(user|group|role):'
ORDER BY "Effect", "Principal";
```

List the policies with values that are no longer accepted:

```sql
SELECT "Id", "Name", "Principal", "ResourcePattern", "Effect", "Actions"
FROM "Policies"
WHERE "IsEnabled" AND NOT "IsDeleted"
  AND NOT (
    "Name" ~ '[^[:space:]]' AND "Name" !~ '[[:cntrl:]]'
    AND ("Principal" = '*' OR (
      "Principal" ~ '^([^:]+|(user|role|f:[^:]+):.+|group:/*[^/].*)$'
      AND "Principal" !~ '[*[:cntrl:]]|^[[:space:]]|[[:space:]]$|^(user|role|group):/*[[:space:]]'))
    AND "ResourcePattern" ~ '^([*][*]?$|/[*][*]|/secrets/.)'
    AND "ResourcePattern" !~ '[[:cntrl:]]|[[:space:]]$'
    AND "Effect" IN ('Allow', 'Deny')
    AND "Actions" ~* '^([[:space:],]*(secrets:(read|write|delete|[*])|[*])[[:space:]]*(,|$))+[[:space:],]*$')
ORDER BY "Name";
```

This query is slightly stricter than the API: it also lists partial action wildcards such as `secrets:r*`, which are valid. After the upgrade, the API logs the invalid enabled policies at startup (ID, name and reason, at most 50), as warnings that start with `Invalid policy`. If the database is unavailable at startup, it logs that it could not check.

Correct, disable or delete invalid policies with `/api/policies`. That needs the `secret-admin` role and does not depend on policies, so a Deny cannot lock administrators out of it.

Role names must match exactly, including case: a role written as `Secret-Admin` no longer counts as `secret-admin`.

### Upgrading: Audit Entries

[What is recorded](api/README.md#what-is-recorded) describes the audit entries. There is no database migration, and existing entries are not changed. Check the following when you upgrade:

- **The API needs a working audit log.** If an entry cannot be saved, secret values are not returned, and secrets and policies are not changed (`503`). Alert on `Failed to save audit entry` in the application log. The database user needs `INSERT` on `"AuditLogs"`, and archiving must not lock the table for long. While the table is locked, reading a secret returns `503` after about 10 seconds, because the API tries twice to save an entry. Denied requests and lists are answered after about 5 seconds. A change first waits for the ordinary command timeout (30 seconds by default), so it returns `503` after about 40 seconds.
- **Overlapping changes:** updating or deleting a secret, and updating or deleting a policy, now returns `409` if another request changed it at the same time. Nothing is saved, and clients decide whether to repeat the request. The check uses the existing `UpdatedAt` column, so set a new `"UpdatedAt"` if you change these tables with SQL while the API is running.
- **Clients:** a denied operation on a secret now always returns `403`. Earlier versions returned `401` (read, update, delete, restore), `400` (create) or an empty list with `200` (versions). Clients that react to `401` by logging in again no longer do so when access is denied.
- **Saved queries and alerts:** a request now has one entry. Operations on single secrets and on policies have the resource types `Secret` and `Policy`, also when they fail. Entries from earlier versions can have `SECRETS` and `POLICIES`, so search for both to cover the whole period. Use `result=FAILED` to find failed and denied requests, because `FAILED_ACCESS` is now only used for requests that are not one of these operations.
- **Source addresses:** earlier versions could store IPv4 addresses as `::ffff:192.0.2.1`. Include both forms when you search older entries with SQL.
- **Ignored paths:** `/health` and `/alive` are always ignored, in addition to `AuditLogging:IgnorePaths`.

### Upgrading: Stored Secrets

Creating and updating secrets now works on PostgreSQL. Earlier versions could not save them, because each secret refers to a row in `"EncryptionKeys"` that was never added. That table now lists the master keys in use: see [Master Key](SETUP.md#master-key).

- **Apply the database migration before you start the new version** (`MasterKeyRegistry`). It removes two unused columns from `"EncryptionKeys"`. Upgrade all API instances: earlier versions cannot read the values that this version stores.
- **The database user needs** `SELECT` and `INSERT` on `"EncryptionKeys"`.
- **No stored secrets need to be converted,** because a database with the original constraints cannot contain any.
- **If somebody removed the constraint or added rows to `"EncryptionKeys"` by hand,** the database can contain secrets from an earlier version. This version cannot read them, and there is no setting that changes that: reading returns `500`. Read the values with the earlier version **before** you upgrade, and store each of them again with `PUT /api/secrets/{name}` afterwards. This query lists them before the upgrade:

  ```sql
  SELECT "Name", "UpdatedAt" FROM "Secrets" WHERE NOT "IsDeleted" ORDER BY "Name";
  ```

  Then put a removed constraint back. This fails as long as a secret from the earlier version remains, also if it is marked as deleted:

  ```sql
  ALTER TABLE "Secrets" ADD CONSTRAINT "FK_Secrets_EncryptionKeys_EncryptionKeyId"
    FOREIGN KEY ("EncryptionKeyId") REFERENCES "EncryptionKeys" ("Id") ON DELETE RESTRICT;
  ```

- **Restoring a version** works after the next upgrade: see [Version History](#upgrading-version-history).
- **Back up the master key.** Secrets cannot be read without the key that protected them, and the API now reports when another key is loaded.

### Upgrading: Version History

Keydral now keeps the value of every version of a secret, encrypted, and can [restore](api/README.md#restore-secret-version) it. Earlier versions of Keydral overwrote the previous value.

- **Apply the database migration before you start the new version** (`SecretVersionEncryption`). It adds the missing encryption columns to `"SecretVersions"`. The new version cannot create or update secrets without them.
- **The history of an existing secret starts with its current value.** The migration copies that value, still encrypted, to `"SecretVersions"` under its current version number. It needs no master key. Values that were overwritten before the upgrade are lost: a secret with version number 5 has no versions 1 to 4, and restoring one of them returns `404`. `createdBy` is `null` for a copied version other than 1, because it was not recorded.
- **Values that cannot be decrypted are not copied:** those without a complete set of encryption fields, or whose master key is not in `"EncryptionKeys"`. See [Stored Secrets](#upgrading-stored-secrets).
- **Stop all instances of the earlier version soon after the migration.** They still work, but do not save versions. If one of them changes a secret, the new version copies that value to the history the next time the secret is updated or restored. If the secret is changed twice by earlier instances, the value in between is lost.
- **The API's database user needs** only `SELECT` and `INSERT` on `"SecretVersions"`. The first version of `migrate` also gave it `UPDATE`. Run `migrate` from the new image once to remove that, even if there are no new migrations.
- **All versions are kept,** also after a secret is deleted. The table grows with every change. To remove a value completely, see [below](#remove-an-earlier-value).
- **Undoing the migration deletes the version history.** Current values are not affected.
- **Clients:** restoring returned `501` before. It now returns `200` with the new version number, without the value.

#### Remove an Earlier Value

A value that must not exist any more, not even encrypted, has to be removed from the database by hand. Follow this order:

1. Store a new value with `PUT /api/secrets/{name}`. If you skip this step and remove the version that is still current, the API copies its value back to the history the next time the secret changes.
2. List the versions with `keydral secret versions <name>`, or with `GET /api/secrets/{name}/versions`, which returns them in pages. A version that was restored from the unwanted one has the same value, so remove it too.
3. Delete the versions, but never the current one:

   ```sql
   DELETE FROM "SecretVersions" v
   USING "Secrets" s
   WHERE s."Id" = v."SecretId"
     AND s."Name" = 'db-password'
     AND NOT s."IsDeleted"
     AND v."VersionNumber" IN (3, 5)
     AND v."VersionNumber" < s."CurrentVersion";
   ```

4. Look for deleted secrets with the same name. They are not in the version list, and there can be several:

   ```sql
   SELECT "Id", "CreatedAt", "DeletedAt" FROM "Secrets"
   WHERE "Name" = 'db-password' AND "IsDeleted"
   ORDER BY "DeletedAt";
   ```

   Delete each one that can have the value. That also deletes all its versions. The audit log is kept, but its entries lose the ID of the secret:

   ```sql
   DELETE FROM "Secrets" WHERE "Id" = '<id>' AND "IsDeleted";
   ```

5. Remove the value from the database backups as well.

If no secret in use has the name, start with step 4.

### Upgrading: Paged Version List

`GET /api/secrets/{name}/versions` now returns the versions in [pages](api/README.md#get-secret-versions), like the other lists. There is no database migration.

- **Clients must be changed:** the versions are in `items` of a JSON object. Earlier versions returned a JSON array. Without `pageSize`, a page has at most 50 versions, so follow the pages until `hasNextPage` is `false`.
- **Upgrade the API before the CLI.** `keydral secret versions` cannot read the answer of an earlier API.

### Upgrading: Names of Deleted Secrets

The name of a [deleted secret](api/README.md#delete-secret) can now be used again, for a new and separate secret. Earlier versions returned `409`.

- **Apply the database migration before you start the new version** (`ReuseDeletedSecretNames`). The unique index on the name of a secret now covers only secrets that are not deleted. Without the migration, using such a name again still returns `409`.
- **`"DeletedAt"` is now set** when a secret is deleted. The migration sets it for secrets that are already deleted, to the time of their last change, which was the deletion.
- **Audit log:** entries now have a `secretId`, which tells secrets with the same name apart.
- **Check your own SQL:** several rows in `"Secrets"` can now have the same `"Name"`. Add `AND NOT "IsDeleted"` to queries that find a secret by its name.
- **The migration cannot be undone** after a name has been used again. The attempt fails and changes nothing.

### Upgrading: Container User

The image now runs as user 1654, the user `app` in the .NET images, unless the deployment sets another user. There is no database migration.

- **Nothing changes for containers with their own user setting,** such as `runAsUser` on Kubernetes, `user` in a Compose file or `docker run --user`. The examples in this guide set the user of the API. The `migrate` service in the Compose file doesn't, and needs no change, because it uses no mounted files.
- **For other containers on a host, change the owner of the mounted files before you start the new version.** User 1654 must be able to read the master key and the private key of the certificate, and to write to the log folder and the files in it:

  ```bash
  sudo chown 1654:1654 <master key file> <certificate key file>
  sudo chmod 600 <master key file> <certificate key file>
  sudo chown -R 1654:1654 <log folder>
  ```

  If you mount a folder that holds one of the keys, user 1654 must be able to open that folder too. You can also keep the owner and set the user that the files belong to, with `user` or `--user`.
- **On Kubernetes, if the pod has no `runAsUser`,** take over the pod's `securityContext` (`runAsUser` and `fsGroup`) and the `defaultMode` of the `keys` volume from the [manifest in this guide](#step-2-write-the-manifests). The owner of files in a Secret volume can't be changed with `chown`. With `fsGroup`, the user can also write to most types of persistent volumes.
- **If you skip these steps,** the API doesn't start without access to the certificate key. Without access to the master key it starts, and `/health` returns `200`, but secrets can't be stored or read. If the user can't open the folder of the master key, the log says `Master key file not found`. Correct the owner then, and don't create a new key: it can't read the stored secrets. Without access to the log folder it writes its log only to the console. After the upgrade, store and read a test secret, and check that the log folder has new entries.
- **Images that you build from this one** also use the new user in their `RUN` steps. Add `USER root` before steps that need it, and `USER 1654` after them.

### Log Rotation

The API writes its log to the console and to `/app/logs/keydral-<date>.txt` in the container. It starts a new file each day and keeps the latest 30. When a file reaches 1 GB, the rest of that day's log goes only to the console.

To limit the size of the files without losing log entries, set these environment variables for the API. With Docker Compose, add them to `environment` of the service `api`:

```yaml
      Serilog__WriteTo__1__Args__fileSizeLimitBytes: "104857600" # 100 MB
      Serilog__WriteTo__1__Args__rollOnFileSizeLimit: "true" # continue in a new file
      Serilog__WriteTo__1__Args__retainedFileCountLimit: "30" # files, not days
```

With Kubernetes, add them to `env` in `keydral.yaml`:

```yaml
            - name: Serilog__WriteTo__1__Args__fileSizeLimitBytes
              value: "104857600" # 100 MB
            - name: Serilog__WriteTo__1__Args__rollOnFileSizeLimit
              value: "true" # continue in a new file
            - name: Serilog__WriteTo__1__Args__retainedFileCountLimit
              value: "30" # files, not days
```

- **The files then use at most about 3 GB** (30 files of 100 MB) for each instance of the API. A day can have several files: `keydral-20260115.txt`, `keydral-20260115_001.txt` and so on.
- **Always set `rollOnFileSizeLimit` together with `fileSizeLimitBytes`.** Without it, nothing more is written to the file that day when the limit is reached.
- **The number `1` is the position of the file log** in `Serilog:WriteTo` in [appsettings.json](../src/Keydral.API/appsettings.json), counted from 0. Position 0 is the console.
- **In Kubernetes, the files are deleted with the pod.** Collect the console log if you need to keep it.

---

## Disaster Recovery

### Recovery Time Objectives

| Scenario                | Recovery Time | Data Loss        |
| ----------------------- | ------------- | ---------------- |
| API crash               | 2-5 minutes   | None (stateless) |
| Single database failure | 15-30 minutes | Up to 1 hour     |
| Regional outage         | 1-4 hours     | 1-24 hours       |

### Recovery Procedures

**API Recovery:**

```bash
# Kubernetes will automatically restart failed pods
kubectl get pods -n keydral

# Watch recovery
kubectl logs -f deployment/keydral -n keydral
```

**Database Recovery:**

These commands delete the current database and replace it with the backup. Everything saved after the backup is lost. Secrets can only be read with the master key that was in use when they were stored, so put [that key](#master-key-protection) in place too.

On a new server, create the users and the database first: see [step 4](#step-4-create-the-tables) of the installation. With Docker Compose, `docker-compose -f docker-compose.prod.yml up -d --wait postgres` does that.

Kubernetes:

```bash
# Stop the API. Continue when all pods are gone
kubectl scale deployment/keydral --replicas=0 -n keydral
kubectl wait --for=delete pod -l app=keydral -n keydral --timeout=2m

# Check the backup, replace the database, count the secrets, and start the API. Each step needs the one before it
export PGSSLMODE=verify-full PGSSLROOTCERT=global-bundle.pem # the file from step 3 of the installation
BACKUP=keydral_20260115_020000.dump
pg_restore -f /dev/null "$BACKUP" \
  && dropdb -h postgres.example.com -U "<administrator>" --force keydral_prod \
  && createdb -h postgres.example.com -U "<administrator>" -O keydral_user keydral_prod \
  && pg_restore -h postgres.example.com -U "<administrator>" -d keydral_prod --exit-on-error "$BACKUP" \
  && psql -h postgres.example.com -U keydral_user -d keydral_prod -c 'SELECT COUNT(*) FROM "Secrets"' \
  && kubectl scale deployment/keydral --replicas=3 -n keydral
```

If the backup is from an earlier version of Keydral, leave out the last command. Delete the migration Job, run `keydral-migrate.yaml` again as in step 4, and then start the API.

Docker Compose, where `up` also runs `migrate`:

```bash
# Check the backup, stop the API, replace the database, count the secrets, and start the API.
# Each step needs the one before it
BACKUP=keydral_20260115_020000.dump
docker-compose -f docker-compose.prod.yml exec -T postgres \
    pg_restore -f /dev/null < "$BACKUP" \
  && docker-compose -f docker-compose.prod.yml stop api \
  && docker-compose -f docker-compose.prod.yml exec -T postgres \
    dropdb -U keydral_user --force keydral_prod \
  && docker-compose -f docker-compose.prod.yml exec -T postgres \
    createdb -U keydral_user keydral_prod \
  && docker-compose -f docker-compose.prod.yml exec -T postgres \
    pg_restore -U keydral_user -d keydral_prod --exit-on-error < "$BACKUP" \
  && docker-compose -f docker-compose.prod.yml exec -T postgres \
    psql -U keydral_user -d keydral_prod -c 'SELECT COUNT(*) FROM "Secrets"' \
  && docker-compose -f docker-compose.prod.yml up -d
```

If a step fails, the API stays stopped. Correct the cause and run the commands again. If the database has already been deleted, leave out `dropdb`.

---

## Performance Optimization

### Query Optimization

`migrate` creates indexes on the names and creation times of secrets, and on the user and time of audit entries. Table and column names need quotes. Run these statements as `keydral_user`:

```sql
-- For a large audit log that is often searched by user, sorted by time. With CONCURRENTLY, the API can save entries
-- meanwhile. If it fails, drop the index before you try again
CREATE INDEX CONCURRENTLY idx_audit_logs_actor_timestamp ON "AuditLogs" ("Actor", "Timestamp" DESC);

-- Monitor query plans
EXPLAIN ANALYZE SELECT * FROM "Secrets" WHERE "CreatedAt" > '2026-01-01';
```

---

## Compliance & Audit

### Audit Log Retention

Retain audit logs for compliance (typically 1-7 years). This copies the entries that are older than a year to cold storage. It doesn't delete them from `"AuditLogs"`:

```bash
# Copy the old entries to a table of their own, export it, and remove it. Each step needs the one before it
ARCHIVE=audit_$(date +%Y%m%d).sql.gz
set -o pipefail # so that a failed export stops the steps after it
export PGSSLMODE=verify-full PGSSLROOTCERT=global-bundle.pem # the file from step 3 of the installation
psql -h postgres.example.com -U keydral_user -d keydral_prod -v ON_ERROR_STOP=1 \
    -c "CREATE TABLE \"AuditLogs_Archive\" AS SELECT * FROM \"AuditLogs\" WHERE \"Timestamp\" < CURRENT_DATE - INTERVAL '1 year'" \
  && (umask 077; pg_dump -h postgres.example.com -U keydral_user -t '"AuditLogs_Archive"' keydral_prod | gzip > "$ARCHIVE") \
  && aws s3 cp "$ARCHIVE" s3://audit-archives/ \
  && psql -h postgres.example.com -U keydral_user -d keydral_prod -c 'DROP TABLE "AuditLogs_Archive"'
```

If a step after the first one fails, the table `"AuditLogs_Archive"` remains. Delete it with the last command before you try again.

### Compliance Requirements

- [ ] SOC 2 Type II certification for production
- [ ] Encryption in transit (TLS 1.2+)
- [ ] Encryption at rest (AES-256)
- [ ] Access controls (RBAC, MFA)
- [ ] Audit logging (immutable, 7+ years retention)
- [ ] Data residency compliance
- [ ] Regular security audits

---

## Support & Troubleshooting

### Check Deployment Status

```bash
# Kubernetes
kubectl get all -n keydral

# Docker Compose
docker-compose -f docker-compose.prod.yml ps
docker-compose -f docker-compose.prod.yml logs api

# Health endpoints
curl https://keydral.example.com/health
```

### Common Issues

| Issue                       | Solution                                    |
| --------------------------- | ------------------------------------------- |
| Pod crashes on startup      | Check logs: `kubectl logs <pod> -n keydral` |
| Database connection timeout | Verify security groups/network policies     |
| `Exception while performing SSL handshake` in the log of `migrate` or the API | The server's certificate isn't trusted, or it is for another host name. Check `Host` and `Root Certificate` in the connection string, and the ConfigMap `keydral-db-ca`: see [step 3](#step-3-configure-postgresql) |
| High API latency            | Check database indexes                      |
| Audit logs filling up       | Configure log archival to cold storage      |

---

## Further Reading

- [Setup Guide](./SETUP.md)
- [API Documentation](./api/)
- [Architecture Decisions](./decisions/)
