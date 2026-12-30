FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /build
COPY . .

ARG PUBLISH_PROFILE
# Emits a warning (NETSDK1194). This is fine.
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet publish -c ${PUBLISH_PROFILE} -o /output

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS final

WORKDIR /app
COPY --from=build /output .

# TODO: healthcheck... somehow
ENTRYPOINT [ "/app/BirthdayBot" ]
