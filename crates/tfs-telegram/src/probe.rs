use super::{MAX_FILE, REQUEST, Session, TRANSFER, kind, number};
use anyhow::{Context, Result, ensure};
use serde_json::json;
use std::{
    fs::File,
    io::{Read, Seek, SeekFrom},
    path::Path,
    time::{Duration, Instant},
};

/// Measurements from one TDLib download. Traffic deltas cover the whole session.
pub struct RangeSample {
    pub elapsed: Duration,
    pub session_bytes: u64,
    pub cached_before: u64,
    pub cached_after: u64,
}

impl Session {
    fn received_bytes(&mut self) -> Result<u64> {
        let stats = self.client.call(
            json!({"@type":"getNetworkStatistics","only_current":true}),
            REQUEST,
        )?;
        let entries = stats["entries"]
            .as_array()
            .context("Нет статистики TDLib")?;
        entries.iter().try_fold(0_u64, |sum, e| {
            let bytes = e["received_bytes"]
                .as_u64()
                .context("Некорректный счётчик TDLib")?;
            sum.checked_add(bytes)
                .context("Переполнение счётчика TDLib")
        })
    }

    /// Fetch one exact ciphertext range from a self-sent NoTFS document and
    /// compare it to a locally authenticated record before reporting success.
    pub fn probe(
        &mut self,
        message_id: i64,
        name: &str,
        offset: u64,
        expected: &[u8],
    ) -> Result<RangeSample> {
        let msg = self.client.call(
            json!({"@type":"getMessage","chat_id":self.saved,"message_id":message_id}),
            REQUEST,
        )?;
        let doc = self.document(&msg).context("Документ недоступен")?;
        ensure!(
            doc.name == name && doc.message_id == message_id,
            "Другой документ"
        );
        let file = &msg["content"]["document"]["document"];
        let file_id = number(file, "id")?;
        let size = file["size"].as_u64().context("Нет размера документа")?;
        let length = expected.len() as u64;
        ensure!(
            file_id > 0
                && size <= MAX_FILE
                && length > 0
                && length <= size
                && offset <= size - length,
            "Диапазон вне документа"
        );
        let cached_before = file["local"]["downloaded_size"]
            .as_u64()
            .context("Нет размера кэша")?;
        let before = self.received_bytes()?;
        let start = Instant::now();
        let result = self.client.call(
            json!({"@type":"downloadFile","file_id":file_id,"priority":16,
            "offset":offset,"limit":length,"synchronous":true}),
            TRANSFER,
        )?;
        let elapsed = start.elapsed();
        ensure!(
            kind(&result) == "file" && result["id"] == file_id && result["size"] == size,
            "Неверный ответ TDLib"
        );
        let prefix = self.client.call(
            json!({"@type":"getFileDownloadedPrefixSize","file_id":file_id,"offset":offset}),
            REQUEST,
        )?;
        ensure!(
            prefix["size"].as_u64().is_some_and(|n| n >= length),
            "Диапазон недоступен"
        );
        let session_bytes = self
            .received_bytes()?
            .checked_sub(before)
            .context("Статистика TDLib сброшена")?;
        let local = &result["local"];
        let cached_after = local["downloaded_size"]
            .as_u64()
            .context("Нет размера кэша")?;
        let path =
            Path::new(local["path"].as_str().context("Нет локального файла")?).canonicalize()?;
        ensure!(path.starts_with(&self.cache), "Файл вне кэша TDLib");
        let mut input = File::open(path)?;
        input.seek(SeekFrom::Start(offset))?;
        let mut data = vec![0; expected.len()];
        input.read_exact(&mut data)?;
        ensure!(data == expected, "Содержимое диапазона не совпало");
        if cached_before == 0 && local["can_be_deleted"] == true {
            let _ = self
                .client
                .call(json!({"@type":"deleteFile","file_id":file_id}), REQUEST);
        }
        Ok(RangeSample {
            elapsed,
            session_bytes,
            cached_before,
            cached_after,
        })
    }
}
