# Supply a trusted digest-pinned .NET 10 Linux runtime with GNU coreutils.
# The build context must be a clean framework-dependent publish directory.
ARG RUNTIME_IMAGE
FROM ${RUNTIME_IMAGE}
WORKDIR /app
COPY *.dll Yabt.RegionalValidation.deps.json Yabt.RegionalValidation.runtimeconfig.json regional-watchdog.sh ./
COPY runtimes/linux-x64/native/ ./runtimes/linux-x64/native/
RUN test -x /bin/sh && timeout --version | grep -q 'GNU coreutils' && date -u -d '2027-01-01T00:00:00Z' +%s && command -v sed
USER 1654:1654
ENTRYPOINT ["/bin/sh", "/app/regional-watchdog.sh"]
