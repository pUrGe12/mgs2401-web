# MGS2401 firmware coverage site — Flask + headless emulator (Render/Docker).
FROM python:3.12-slim-bookworm

# Runtime deps for the .NET (dotnet-portable) emulator build.
RUN apt-get update && apt-get install -y --no-install-recommends \
      ca-certificates curl \
      libicu72 libgssapi-krb5-2 libssl3 libgomp1 libatomic1 zlib1g \
    && rm -rf /var/lib/apt/lists/*

# Fetch the same portable build used locally (kept out of git; ~90 MB download).
ARG ENGINE_URL=https://builds.renode.io/renode-latest.linux-portable-dotnet.tar.gz
RUN mkdir -p /opt/engine \
    && curl -fSL "$ENGINE_URL" -o /tmp/engine.tar.gz \
    && tar -xzf /tmp/engine.tar.gz -C /opt/engine --strip-components=1 \
    && rm /tmp/engine.tar.gz

WORKDIR /app
COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt
COPY . .

ENV RENODE_BIN=/opt/engine/renode \
    MGS2401_CPUS_DIR=/app/platform \
    MGS2401_RUNFOR=0.5 \
    MGS2401_TIMEOUT=90 \
    HOME=/root

# One worker: a single emulation runs at a time; timeout > MGS2401_TIMEOUT.
EXPOSE 5000
CMD ["sh", "-c", "gunicorn -w 1 --timeout 120 -b 0.0.0.0:${PORT:-5000} app:app"]
