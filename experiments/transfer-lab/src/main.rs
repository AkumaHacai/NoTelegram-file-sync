//! In-memory benchmark on deterministic synthetic data only.
use std::io::Write;
use std::time::{Duration, Instant};
use transfer_lab::BLOCK;

#[derive(Clone, Copy, Debug)]
enum Codec {
    Lz4,
    Zstd(i32),
}

impl Codec {
    fn encode(self, input: &[u8]) -> Vec<u8> {
        match self {
            Self::Lz4 => lz4_flex::block::compress(input),
            Self::Zstd(level) => zstd::bulk::compress(input, level).unwrap(),
        }
    }

    fn decode(self, encoded: &[u8], length: usize) -> Vec<u8> {
        match self {
            Self::Lz4 => lz4_flex::block::decompress(encoded, length).unwrap(),
            Self::Zstd(_) => zstd::bulk::decompress(encoded, length).unwrap(),
        }
    }
}

fn logs() -> Vec<u8> {
    let mut data = Vec::with_capacity(BLOCK + 256);
    for i in 0.. {
        writeln!(
            data,
            "event={i} level=info worker={} job=copy path=projects/{}/asset-{}.bin bytes={}",
            i % 7,
            i % 103,
            i % 901,
            (i * 371) % 99991
        )
        .unwrap();
        if data.len() >= BLOCK {
            data.truncate(BLOCK);
            return data;
        }
    }
    unreachable!()
}

fn noise() -> Vec<u8> {
    // Reproducible test fixture, never used for cryptography.
    let mut state = 0x1234_5678_90ab_cdef_u64;
    let mut data = vec![0; BLOCK];
    for bytes in data.chunks_exact_mut(8) {
        state ^= state << 13;
        state ^= state >> 7;
        state ^= state << 17;
        bytes.copy_from_slice(&state.to_le_bytes());
    }
    data
}

fn measure(name: &str, data: &[u8], codec: Codec) {
    const RUNS: usize = 11;
    let mut enc = [Duration::ZERO; RUNS];
    let mut dec = [Duration::ZERO; RUNS];
    let warmup = codec.encode(data);
    assert_eq!(codec.decode(&warmup, data.len()), data);
    for i in 0..RUNS {
        let start = Instant::now();
        let packed = codec.encode(data);
        enc[i] = start.elapsed();
        let start = Instant::now();
        let plain = codec.decode(&packed, data.len());
        dec[i] = start.elapsed();
        assert_eq!(plain, data);
    }
    let speed = |mut t: [Duration; RUNS]| {
        t.sort_unstable();
        data.len() as f64 / 1048576.0 / t[RUNS / 2].as_secs_f64()
    };
    println!(
        "{name},{codec:?},{},{:.2},{:.1},{:.1}",
        warmup.len(),
        warmup.len() as f64 * 100.0 / data.len() as f64,
        speed(enc),
        speed(dec)
    );
}

fn main() {
    let text = logs();
    let random = noise();
    let mut mixed = text.clone();
    mixed[BLOCK / 2..].copy_from_slice(&random[BLOCK / 2..]);
    println!("data,codec,bytes,percent,encode_MiB_s,decode_MiB_s");
    for (name, data) in [("logs", text), ("mixed", mixed), ("noise", random)] {
        for codec in [Codec::Lz4, Codec::Zstd(1), Codec::Zstd(3), Codec::Zstd(6)] {
            measure(name, &data, codec);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn round_trip_including_last_short_block() {
        for codec in [Codec::Lz4, Codec::Zstd(1), Codec::Zstd(3), Codec::Zstd(6)] {
            for data in [vec![], vec![0], vec![7; 17], logs(), noise()] {
                assert_eq!(codec.decode(&codec.encode(&data), data.len()), data);
            }
        }
    }
}
