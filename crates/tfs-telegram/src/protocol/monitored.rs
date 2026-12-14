use super::*;
use crate::transfer::{self, Progress};

const TICK: Duration = Duration::from_millis(100);
const STOP: Duration = Duration::from_secs(5);

impl Client {
    /// Upload the bytes before posting a message. Never cancel via deleteMessages:
    /// TDLib resolves temporary message IDs to permanent IDs after publication.
    pub(crate) fn prepare_document(&mut self, input: Value, size: u64) -> Result<Value> {
        if !transfer::enabled() {
            return Ok(input);
        }
        let mut progress = Progress::new(size, true)?;
        let initial = self.call(
            json!({
                "@type":"preliminaryUploadFile", "file":input,
                "file_type":{"@type":"fileTypeDocument"}, "priority":16
            }),
            REQUEST,
        )?;
        let id = number(&initial, "id")?;
        ensure!(kind(&initial) == "file" && id > 0, "Нет файла для отправки");
        let result = self.wait_upload(initial, id, size, &mut progress);
        if result.is_err() {
            let _ = self.call(
                json!({"@type":"cancelPreliminaryUploadFile","file_id":id}),
                STOP,
            );
        }
        result?;
        Ok(json!({"@type":"inputFileId","id":id}))
    }

    fn wait_upload(
        &mut self,
        mut file: Value,
        id: i64,
        size: u64,
        progress: &mut Progress,
    ) -> Result<()> {
        let end = Instant::now() + TRANSFER;
        loop {
            transfer::check()?;
            ensure!(
                kind(&file) == "file" && file["id"] == id && file["size"] == size,
                "Файл изменился во время отправки"
            );
            let remote = &file["remote"];
            let bytes = remote["uploaded_size"]
                .as_u64()
                .context("Нет размера передачи")?;
            progress.update(bytes)?;
            // A preliminary upload has no persistent remote ID until sendMessage.
            if bytes >= size || remote["is_uploading_completed"] == true {
                progress.update(size)?;
                return transfer::check();
            }
            ensure!(
                remote["is_uploading_active"] == true,
                "Telegram прервал передачу файла"
            );
            // getFile is local; it also covers coalesced or early updateFile events.
            let refresh = Instant::now() + Duration::from_secs(2);
            file = loop {
                transfer::check()?;
                if Instant::now() >= refresh {
                    break self.call(json!({"@type":"getFile","file_id":id}), STOP)?;
                }
                if let Some(mut event) = self.poll(end, TICK)?
                    && kind(&event) == "updateFile"
                    && event["file"]["id"] == id
                {
                    break event["file"].take();
                }
            };
        }
    }

    pub(crate) fn download_document(&mut self, id: i64, size: u64) -> Result<Value> {
        let request = json!({"@type":"downloadFile", "file_id":id,
            "priority":16, "offset":0, "limit":size, "synchronous":true});
        if !transfer::enabled() {
            return self.call(request, TRANSFER);
        }
        let mut progress = Progress::new(size, false)?;
        self.start(request)?;
        let end = Instant::now() + TRANSFER;
        let result: Result<Value> = (|| {
            loop {
                transfer::check()?;
                let Some(event) = self.poll(end, TICK)? else {
                    continue;
                };
                if event["@extra"] == self.seq {
                    return Ok(event);
                }
                if kind(&event) == "updateFile"
                    && event["file"]["id"] == id
                    && let Some(bytes) = event["file"]["local"]["downloaded_size"].as_u64()
                {
                    progress.update(bytes)?;
                }
            }
        })();
        if result.is_err() {
            // This changes @extra. Any late reply to downloadFile is ignored.
            let _ = self.call(
                json!({"@type":"cancelDownloadFile","file_id":id,
                "only_if_pending":false}),
                STOP,
            );
        }
        let file = result?;
        if kind(&file) == "error" {
            return Err(error(&file, "Не удалось загрузить документ"));
        }
        if kind(&file) == "file"
            && file["id"] == id
            && file["size"] == size
            && file["local"]["is_downloading_completed"] == true
        {
            progress.update(size)?;
        }
        transfer::check()?;
        Ok(file)
    }
}
