# Monitoring

## Health endpoint

`GET /health/ready` returns `200 ready` only when:

- the web app is listening,
- it can connect to PostgreSQL, and
- the background worker's heartbeat is current.

Otherwise it returns `503`. The Docker health check calls it over loopback HTTPS. Docker marks the container
`unhealthy` but does not restart it for that alone; alert on the status and read the logs.

```sh
docker inspect --format '{{.State.Health.Status}}' acre
curl --fail --silent --show-error https://acre.example.com/health/ready
```

If initialization or migrations fail, or the app or worker exits unexpectedly, the supervisor exits with a non-zero
code and Docker's restart policy applies.

## Logs

```sh
docker logs --tail 200 acre
docker logs --follow acre
```

The container logs the supervisor, PostgreSQL startup and shutdown, migrations and the app.

## In-app alerts

The dashboard shows open alerts and counts (review items without owner, open, overdue, issues to resolve, failed emails).
The fallback mailbox receives a digest when alerts open or change. Alerts include:

| Alert | Typical action |
| --- | --- |
| Synchronization failed / coverage incomplete | Check the source's connection test and permissions. |
| Connection test failed | Fix the source settings, then test again. |
| Review items without owner | Assign owners to review items or folders. |
| Dynamic rule without a folder | Choose another folder for the rule under **Folders → Dynamic**, turn it off or delete it. |
| Owner unusable | Fix the directory account or assign another owner. |
| Review overdue / issue reported | Follow up with the owner or record a resolution. |
| Test email failed / delivery failing | Check the mail server or Exchange Online; see **Activity → Mail delivery**. |
| Background task failed | Read the container logs. |

All alerts, including cleared ones, are listed under **Activity → Alerts**.

## Planned stops

```sh
docker stop -t 120 acre
```

The app and worker stop before PostgreSQL. Use the same timeout for `docker restart`.
